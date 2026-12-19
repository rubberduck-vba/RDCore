using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Analyzers;
using RDCore.Diagnostics.Handlers;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A module the host has no model of is told none of what its model decides: the analyzers that say it of every handler without one are not asked. A module
/// with a model, and the syntax errors of one without, keep their findings. A form whose designer's library the project does not reference says so, with the fix
/// that references it (RDC01007).
/// </summary>
[TestClass]
public sealed class FormWithoutAModelDiagnosticsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-no-model-ws");

    private const string QueryClose = "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)\r\nEnd Sub\r\n";

    private static string FormText(string name, string code = QueryClose) => string.Join("\r\n",
        "VERSION 5.00",
        $"Begin {{C62A69F0-16DC-11CE-9E98-00AA00574A4F}} {name} ",
        $"   Caption         =   \"{name}\"",
        "End",
        $"Attribute VB_Name = \"{name}\"",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        code);

    private static string ModuleText(string name, string code = QueryClose) => $"Attribute VB_Name = \"{name}\"\r\nOption Explicit\r\n" + code;

    private static FormDescriptor MSFormsForm(string name)
        => new(name, FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId), new Dictionary<string, string>(), []);

    private static FormDescriptor VisualBasicForm(string name)
        => new(name, FormDesignerKind.VisualBasic6, new FormControlClass("VB", "Form", null), new Dictionary<string, string>(), []);

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IPlatformOrchestrationService _orchestration = Substitute.For<IPlatformOrchestrationService>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();
    private readonly IWorkspaceProjects _projects = Substitute.For<IWorkspaceProjects>();
    private readonly List<DiagnoseDocumentPayload> _asked = [];

    private WorkspaceDocument _document = null!;
    private Uri _uri = null!;

    // the host's address of the module, as the workspace defines it.
    private static Uri AddressOf(string name) => SymbolUri.Module(SymbolUri.Root(Root), name);

    // a module of the workspace, which the project lists, with the references the project has.
    private void WorkspaceHas(string file, string text, FormDescriptor? designer, params string[] references)
    {
        _document = new WorkspaceDocument($"src/{file}", Root, text);
        _uri = _document.Id.Uri.ToUri();
        var parse = new ModuleParser().Parse(_uri, text) with { Designer = designer };
        _documents.WorkspaceRoot.Returns(Root);
        _documents.TryGetDocument(_uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = _document; return true; });
        _documents.GetAllDocuments().Returns([_document]);
        _parsing.TryGetCached(_uri, Arg.Any<int>(), out Arg.Any<ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        _parsing.TryGetCached(_uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = parse; return true; });
        _parsing.ParseDocumentAsync(_uri, Arg.Any<CancellationToken>()).Returns(parse);
        _projects.Projects.Returns([new WorkspaceProject(Root, new ProjectFile(Root, new RDCoreProject
        {
            References = [.. references.Select(name => new RDCoreReference { Name = name })],
            Modules = [new RDCoreModule { RelativeUri = $"src/{file}" }],
        }))]);
    }

    // a host that has analyzed the module: its model has no declaration, which is what the host says of a form whose events it does not know.
    private void HostHasAModelOf(string module)
    {
        var host = Substitute.For<IRDCoreClientApp>();
        host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(SemanticAnalysis)] });
        host.SendRequestAsync<HostSemanticsParams, HostSemanticsResult>(Arg.Any<HostSemanticsParams>(), Arg.Any<CancellationToken>())
            .Returns(new HostSemanticsResult { Json = PlatformJson.Serialize(new SemanticsPayload([new ModuleSemanticsDto(AddressOf(module), true, [], [], [])])) });
        _orchestration.RuntimeEnvironment.Returns(host);
    }

    // the core extension, whose analyzers are the real ones that report an `As Integer` and a parameter with no mechanism.
    private IRDCoreClientApp CoreExtension()
    {
        var handler = new DiagnoseDocumentHandler(new DiagnosticFactory(),
            [new IntegerDataTypeAnalyzer(), new ImplicitByRefModifierAnalyzer(Microsoft.Extensions.Options.Options.Create(new RDCore.Diagnostics.DiagnosticsOptions()))],
            NullLogger<DiagnoseDocumentHandler>.Instance);
        var app = Substitute.For<IRDCoreClientApp>();
        app.ExtensionInfo.Returns(new ExtensionInfo
        {
            Name = "RDCore.Diagnostics.exe",
            Title = "RDCore.Diagnostics",
            Version = new Version(1, 0),
            Publisher = "publisher",
            PublisherWebUrl = "https://example.test",
            Description = "desc",
            FileHash = "hash",
            Capabilities = [new PlatformExtensionServerCapability(nameof(DiagnoseDocument))],
            DiagnosticPrefix = "RDC",
            IsCoreExtension = true,
        });
        app.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        app.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(Arg.Any<DiagnoseDocumentParams>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<DiagnoseDocumentParams>();
                _asked.Add(PlatformJson.Deserialize<DiagnoseDocumentPayload>(request.Json)!);
                return handler.Handle(request, CancellationToken.None);
            });
        return app;
    }

    private async Task<Diagnostic[]> DiagnosedAsync(
        bool withExtension = true, AnalysisPhase phase = AnalysisPhase.All, IDisabledDiagnostics? disabled = null, Func<SupportedLanguage>? language = null)
    {
        IRDCoreClientApp[] extensions = withExtension ? [CoreExtension()] : [];
        _orchestration.Extensions.Returns(extensions);
        var sut = new DocumentDiagnosticsService(_documents, _parsing, _orchestration, _symbols, new WorkspaceRefresh(TimeSpan.Zero),
            NullLogger<DocumentDiagnosticsService>.Instance, disabled: disabled, projects: _projects, language: language);
        return [.. (await sut.GetPhaseAsync(_uri, phase, CancellationToken.None)).Diagnostics];
    }

    private static string[] CodesOf(IEnumerable<Diagnostic> diagnostics) => [.. diagnostics.Select(diagnostic => diagnostic.Code?.String ?? string.Empty).Order()];

    private static IDisabledDiagnostics Disabling(string code)
    {
        var disabled = Substitute.For<IDisabledDiagnostics>();
        disabled.Codes.Returns(new HashSet<RDCoreDiagnosticCode> { RDCoreDiagnosticCode.TryParse(code, out var parsed) ? parsed : throw new ArgumentException(code) });
        return disabled;
    }

    private static readonly string[] WhatTheModelDecides = ["RDC00104", "RDC00201", "RDC01001", "RDC01002", "RDC01017"];

    private string[] DisabledInWhatWasAsked(string module)
        => [.. _asked.Single(payload => payload.ModuleName == module).DisabledCodes.Select(code => code.ToString()).Order()];

    // the form of the reported case: its handler of an event is the event's to write, and the host has no model of it (not synced yet, a module it does not have).
    [TestMethod]
    [DataRow("GameForm.frm", true, DisplayName = "a form")]
    [DataRow("Helpers.bas", false, DisplayName = "a standard module")]
    public async Task AModuleTheHostHasNoModelOf_IsToldNoneOfWhatItsModelDecides(string file, bool isForm)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        WorkspaceHas(file, isForm ? FormText(name) : ModuleText(name), isForm ? MSFormsForm(name) : null, "MSForms");

        var diagnostics = await DiagnosedAsync();

        CollectionAssert.AreEqual(WhatTheModelDecides, DisabledInWhatWasAsked(name));
        CollectionAssert.DoesNotContain(CodesOf(diagnostics), "RDC00201");
        CollectionAssert.DoesNotContain(CodesOf(diagnostics), "RDC00104");
    }

    [TestMethod]
    public async Task AModuleTheHostHasAModelOf_IsAskedOfEveryAnalyzer_AsItWas()
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"), "MSForms");
        HostHasAModelOf("GameForm");

        var diagnostics = await DiagnosedAsync();

        Assert.IsEmpty(DisabledInWhatWasAsked("GameForm"));
        CollectionAssert.IsSubsetOf(new[] { "RDC00104", "RDC00201" }, CodesOf(diagnostics), "this model says nothing of the handler, which is then told");
    }

    [TestMethod]
    public async Task TheSyntaxErrorsOfAModuleTheHostHasNoModelOf_AreTold()
    {
        WorkspaceHas("Helpers.bas", ModuleText("Helpers", "Public Sub Foo()\r\n    Dim x As\r\nEnd Sub\r\n"), null);

        var diagnostics = await DiagnosedAsync();

        Assert.IsTrue(diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Range.Start.Line == 3),
            "the syntax error is told where it is: " + string.Join(", ", diagnostics.Select(diagnostic => $"{diagnostic.Code?.String}@{diagnostic.Range.Start.Line}")));
    }

    [TestMethod]
    public async Task TheCodesTheWorkspaceDisables_AreDisabledAsWell_ForAModuleTheHostHasNoModelOf()
    {
        WorkspaceHas("Helpers.bas", ModuleText("Helpers"), null);

        await DiagnosedAsync(disabled: Disabling("RDC00314"));

        CollectionAssert.AreEqual(new[] { "RDC00104", "RDC00201", "RDC00314", "RDC01001", "RDC01002", "RDC01017" }, DisabledInWhatWasAsked("Helpers"));
    }

    // RDC01007 of a form: the library its designer says its class is of is not among the project's references.
    [TestMethod]
    [DataRow("MSForms", true, DisplayName = "a UserForm, and no reference to MSForms")]
    [DataRow("VB", false, DisplayName = "a Visual Basic 6.0 form, and no reference to VB")]
    public async Task AFormOfALibraryTheProjectDoesNotReference_SaysSo_OnceAndWithTheFixThatReferencesIt(string library, bool isUserForm)
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), isUserForm ? MSFormsForm("GameForm") : VisualBasicForm("GameForm"));

        var diagnostics = await DiagnosedAsync();

        var missing = diagnostics.Single(diagnostic => diagnostic.Code?.String == "RDC01007");
        Assert.AreEqual(DiagnosticSeverity.Error, missing.Severity);
        Assert.AreEqual((0, 0), (missing.Range.Start.Line, missing.Range.Start.Character));
        StringAssert.Contains(missing.Message, "GameForm");
        StringAssert.Contains(missing.Message, library);
        var fix = DiagnosticFixes.Of(missing)?.Project;
        Assert.IsNotNull(fix);
        CollectionAssert.AreEqual(new[] { ProjectChange.AddReference(library) }, fix.Changes.ToArray());
        StringAssert.Contains(fix.Title, library);
    }

    [TestMethod]
    public async Task AFormOfALibraryTheProjectDoesNotReference_SaysSo_WithNoExtensionToo_ByTheStaticPhaseOnly()
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"));

        CollectionAssert.AreEqual(new[] { "RDC01007" }, CodesOf(await DiagnosedAsync(withExtension: false)));
        Assert.IsFalse(CodesOf(await DiagnosedAsync(phase: AnalysisPhase.Runtime)).Contains("RDC01007"));
    }

    [TestMethod]
    [DataRow("MSForms", DisplayName = "MSForms, as the project names it")]
    [DataRow("msforms", DisplayName = "MSForms, in another case")]
    public async Task AFormOfALibraryTheProjectReferences_IsNotToldToReferenceIt(string reference)
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"), reference);

        Assert.IsFalse(CodesOf(await DiagnosedAsync()).Contains("RDC01007"));
    }

    [TestMethod]
    public async Task AModuleWithNoDesigner_IsToldNothingOfALibrary()
    {
        WorkspaceHas("Helpers.bas", ModuleText("Helpers"), null);

        Assert.IsFalse(CodesOf(await DiagnosedAsync()).Contains("RDC01007"));
    }

    [TestMethod]
    public async Task TheFindingThatAFormsLibraryIsNotReferenced_IsNotToldWhenItsCodeIsDisabled()
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"));

        Assert.IsFalse(CodesOf(await DiagnosedAsync(disabled: Disabling("RDC01007"))).Contains("RDC01007"));
    }

    [TestMethod]
    public async Task AFormOfALibraryTheLanguageReferences_IsNotToldToReferenceIt()
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), VisualBasicForm("GameForm"));

        Assert.IsFalse(CodesOf(await DiagnosedAsync(language: () => SupportedLanguages.VB6)).Contains("RDC01007"));
    }

    // the messages are the workspace's resources, in English and in French: each is translated, and a translation has the places the wording fills.
    [TestMethod]
    [DataRow("FormLibraryNotReferenced")]
    [DataRow("FormLibraryNotReferenced_Fix")]
    public void EachMessage_IsTranslated_WithTheSameArguments(string name)
    {
        string Wording(CultureInfo culture)
        {
            var strings = WorkspaceMessagesResources.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
            Assert.IsNotNull(strings, culture.Name);
            return strings.GetString(name) ?? throw new AssertFailedException($"{name} is not in the resources ({culture.Name})");
        }

        var english = Wording(CultureInfo.InvariantCulture);
        var french = Wording(CultureInfo.GetCultureInfo("fr"));

        Assert.AreNotEqual(english, french, name);
        var places = (string text) => System.Text.RegularExpressions.Regex.Matches(text, @"\{\d\}").Select(match => match.Value).Distinct().Order().ToArray();
        CollectionAssert.AreEqual(places(english), places(french), name);
    }

    private static System.Resources.ResourceManager WorkspaceMessagesResources { get; }
        = new("RDCore.LanguageServer.Workspace.WorkspaceMessages", typeof(RDCore.LanguageServer.Workspace.WorkspaceDocument).Assembly);
}
