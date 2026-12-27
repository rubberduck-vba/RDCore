using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Model;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Diagnostics;

/// <summary>
/// <c>RDC00222</c>: an event handler with no <c>On Error</c> statement that handles errors is a hint on its name, as an error raised in it ends the
/// program. A class's <c>Class_Initialize</c> and a form's <c>Initialize</c> handler are left out: their error goes to the caller.
/// </summary>
[TestClass]
public sealed class UnhandledErrorInEventHandlerAnalyzerTests
{
    private static readonly string SourceClass = ModuleWorkspace.ClassModule("Source", "Public Event Changed()", "Public Event Initialize()");

    private static string Listener(params string[] members) => ModuleWorkspace.ClassModule("Listener",
    [
        "Private WithEvents Watched As Source",
        .. members,
        "Private Sub DoWork()",
        "    Debug.Print 1",
        "End Sub",
    ]);

    private static string Handler(string name, string body) => $"Private Sub {name}\r\n{body}\r\nEnd Sub";

    private static AnalyzerFinding[] Findings(string source, ModuleSemanticsDto? model)
    {
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, "Listener.cls"));
        return [.. new UnhandledErrorInEventHandlerAnalyzer()
            .Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model))
            .OrderBy(finding => finding.Range.Start)];
    }

    private static async Task<AnalyzerFinding[]> FindAsync(string listener)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(
            [("Source", SourceClass), ("Listener", listener)], ModuleWorkspace.StandardModule("Program", "Option Explicit"));
        return Findings(listener, payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Listener"));
    }

    private static string[] Reported(AnalyzerFinding[] findings, params string[] names)
        => [.. names.Where(name => findings.Any(finding => finding.Message
            == AnalyzerMessages.Format(RDCoreDiagnosticsResources.UnhandledErrorInEventHandler_Message, name)))];

    [TestMethod]
    public async Task AHandlerWithNoOnError_IsAHint_OnItsName()
    {
        var source = Listener(Handler("Watched_Changed()", "    DoWork"));

        var finding = Assert.ContainsSingle(await FindAsync(source));

        Assert.AreEqual(RDCoreDiagnosticId.UnhandledErrorInEventHandler.ToCode(), finding.Code);
        Assert.AreEqual(DiagnosticSeverity.Hint, finding.Severity);
        Assert.AreEqual(AnalyzerMessages.Format(RDCoreDiagnosticsResources.UnhandledErrorInEventHandler_Message, "Watched_Changed"), finding.Message);
        var line = Array.IndexOf(source.Split("\r\n"), "Private Sub Watched_Changed()");
        Assert.AreEqual(new SourceRange(new SourcePosition(line, 12), new SourcePosition(line, 27)), finding.Range);
    }

    [TestMethod]
    [DataRow("    On Error GoTo 0\r\n    DoWork", DisplayName = "On Error GoTo 0 alone")]
    [DataRow("    On Error GoTo -1\r\n    DoWork", DisplayName = "On Error GoTo -1 alone")]
    [DataRow("    Dim n As Integer\r\n    n = 40000", DisplayName = "a literal the variable does not hold")]
    public async Task NoHandledOnErrorAndSomethingThatCanFail_IsReported(string body)
        => Assert.ContainsSingle(await FindAsync(Listener(Handler("Watched_Changed()", body))));

    [TestMethod]
    [DataRow("    On Error GoTo Failed\r\n    DoWork\r\nFailed:", DisplayName = "On Error GoTo a label")]
    [DataRow("    On Error GoTo 100\r\n    DoWork\r\n100:", DisplayName = "On Error GoTo a line number")]
    [DataRow("    On Error Resume Next\r\n    DoWork", DisplayName = "On Error Resume Next")]
    [DataRow("    DoWork\r\n    On Error Resume Next\r\n    DoWork", DisplayName = "an On Error after a first statement")]
    [DataRow("", DisplayName = "an empty body")]
    [DataRow("    Dim n As Long\r\n    n = 1\r\n    Exit Sub", DisplayName = "nothing that can fail")]
    public async Task AHandledOnError_OrNothingThatCanFail_IsNotReported(string body)
        => Assert.IsEmpty(await FindAsync(Listener(Handler("Watched_Changed()", body))));

    [TestMethod]
    public async Task OnlyTheHandlersWhoseErrorEndsTheProgram_AreReported()
    {
        var findings = await FindAsync(Listener(
            Handler("Watched_Changed()", "    DoWork"),
            Handler("Watched_Initialize()", "    DoWork"),
            Handler("Class_Initialize()", "    DoWork"),
            Handler("Class_Terminate()", "    DoWork"),
            Handler("Save_Click()", "    DoWork"),
            Handler("Watched_Missing()", "    DoWork")));

        Assert.HasCount(3, findings);
        CollectionAssert.AreEqual(new[] { "Watched_Changed", "Watched_Initialize", "Class_Terminate" },
            Reported(findings, "Watched_Changed", "Watched_Initialize", "Class_Terminate"));
    }

    [TestMethod]
    public void AModuleWithNoSemantics_HasNoFinding()
        => Assert.IsEmpty(Findings(Listener(Handler("Watched_Changed()", "    DoWork")), null));

    private static async Task<AnalyzerFinding[]> FormFindingsAsync(
        SupportedLanguage? language, ModuleWorkspace.WorkspaceLibraries libraries, string header, FormDescriptor designer, params string[] handlers)
    {
        var form = header + "Attribute VB_Name = \"Form1\"\r\nAttribute VB_PredeclaredId = True\r\nOption Explicit\r\n"
            + string.Join("\r\n", handlers) + "\r\nPrivate Sub DoWork()\r\n    Debug.Print 1\r\nEnd Sub\r\n";
        var payload = await ModuleWorkspace.SemanticsAsync(
            [], ModuleWorkspace.StandardModule("Program", "Option Explicit"), language: language, libraries: libraries, forms: [("Form1", form, designer)]);
        return Findings(form, payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Form1"));
    }

    [TestMethod]
    public async Task AUserFormsHandlers_AreReported_ButItsInitialize()
    {
        var msforms = new LibraryDescription
        {
            Name = "MSForms",
            Classes =
            [
                new ClassDescription { Name = "UserForm", Events = [new EventDescription { Name = "Click" }] },
                new ClassDescription { Name = "TextBox", Events = [new EventDescription { Name = "Change" }] },
                new ClassDescription { Name = "Control" },
            ],
        };
        var designer = new FormDescriptor(
            "Form1", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId), new Dictionary<string, string>(),
            [new FormControlDescriptor("TextBox1", new FormControlClass("MSForms", "TextBox"), TabIndex: null, Index: null, [])]);

        var findings = await FormFindingsAsync(
            null, new(["MSForms"], new InMemoryLibrarySource(msforms)), "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 \r\n   Caption         =   \"Form1\"\r\nEnd\r\n", designer,
            Handler("UserForm_Initialize()", "    DoWork"),
            Handler("UserForm_Terminate()", "    DoWork"),
            Handler("UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    DoWork"),
            Handler("UserForm_Click()", "    DoWork"),
            Handler("TextBox1_Change()", "    DoWork"));

        Assert.HasCount(4, findings);
        CollectionAssert.AreEqual(new[] { "UserForm_Terminate", "UserForm_QueryClose", "UserForm_Click", "TextBox1_Change" },
            Reported(findings, "UserForm_Terminate", "UserForm_QueryClose", "UserForm_Click", "TextBox1_Change"));
    }

    [TestMethod]
    public async Task AVisualBasicFormsLoad_IsReported_AndItsInitializeIsNot()
    {
        var vb = new LibraryDescription
        {
            Name = "VB",
            Classes = [new ClassDescription { Name = "Form", Events = [new EventDescription { Name = "Initialize" }, new EventDescription { Name = "Load" }] }],
        };
        const string header = "VERSION 5.00\r\nBegin VB.Form Form1 \r\n   Caption         =   \"Form1\"\r\nEnd\r\n";

        var findings = await FormFindingsAsync(
            SupportedLanguages.VB6, new([], new InMemoryLibrarySource(vb)), header, FormDesigner.Read(header + "Attribute VB_Name = \"Form1\"\r\n")!,
            Handler("Form_Initialize()", "    DoWork"),
            Handler("Form_Load()", "    DoWork"));

        Assert.ContainsSingle(findings);
        CollectionAssert.AreEqual(new[] { "Form_Load" }, Reported(findings, "Form_Load"));
    }
}
