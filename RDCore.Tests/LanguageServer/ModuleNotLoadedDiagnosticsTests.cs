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
/// A module the environment host refused the code of is not loaded and has no model: no analyzer is asked of it, and it has the warning that it was not loaded
/// (RDC31005) and nothing else; of a form whose designer's library the project does not reference, it says so, with the fix (RDC01007). A module the host has
/// not been sent yet is not refused.
/// </summary>
[TestClass]
public sealed class ModuleNotLoadedDiagnosticsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-not-loaded-ws");

    private const string HostsError = "The declared type 'MSForms.Label' could not be resolved: 'MSForms' is not a project or a module that this project can see.";

    private const string QueryClose = "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)\r\nEnd Sub\r\n";

    private static string FormText(string name) => string.Join("\r\n",
        "VERSION 5.00",
        $"Begin {{C62A69F0-16DC-11CE-9E98-00AA00574A4F}} {name} ",
        $"   Caption         =   \"{name}\"",
        "End",
        $"Attribute VB_Name = \"{name}\"",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        QueryClose);

    private static string ModuleText(string name) => $"Attribute VB_Name = \"{name}\"\r\nOption Explicit\r\n" + QueryClose;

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
        _symbols.LoadFailureOf(Arg.Any<Uri>()).Returns([]);
    }

    // a module is known by its whole address, which Uri's own equality does not tell: it leaves the part after a # out.
    private void HostRefused(string module, params string[] errors)
    {
        var address = AddressOf(module).AbsoluteUri;
        _symbols.LoadFailureOf(Arg.Is<Uri>(uri => uri.AbsoluteUri == address)).Returns(errors);
    }

    // the core extension, whose analyzers are the real ones that report an `As Integer` and a parameter with no mechanism: of a module with no model, as
    // every module here, they report the handler's.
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

    private async Task<Diagnostic[]> DiagnosedAsync(bool withExtension = true, AnalysisPhase phase = AnalysisPhase.All, IDisabledDiagnostics? disabled = null)
    {
        IRDCoreClientApp[] extensions = withExtension ? [CoreExtension()] : [];
        _orchestration.Extensions.Returns(extensions);
        var sut = new DocumentDiagnosticsService(_documents, _parsing, _orchestration, _symbols, new WorkspaceRefresh(TimeSpan.Zero),
            NullLogger<DocumentDiagnosticsService>.Instance, disabled: disabled, projects: _projects);
        return [.. (await sut.GetPhaseAsync(_uri, phase, CancellationToken.None)).Diagnostics];
    }

    private static string[] CodesOf(IEnumerable<Diagnostic> diagnostics) => [.. diagnostics.Select(diagnostic => diagnostic.Code?.String ?? string.Empty).Order()];

    private static IDisabledDiagnostics Disabling(string code)
    {
        var disabled = Substitute.For<IDisabledDiagnostics>();
        disabled.Codes.Returns(new HashSet<RDCoreDiagnosticCode> { RDCoreDiagnosticCode.TryParse(code, out var parsed) ? parsed : throw new ArgumentException(code) });
        return disabled;
    }

    // the form of the author's case: its code is refused by the host, and its handler of an event is the event's to write.
    [TestMethod]
    [DataRow(true, DisplayName = "with the core extension")]
    [DataRow(false, DisplayName = "with no extension")]
    public async Task AFormTheHostRefused_HasOnlyTheWarningThatItWasNotLoaded(bool withExtension)
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"), "MSForms");
        HostRefused("GameForm", HostsError, "another error");

        var diagnostics = await DiagnosedAsync(withExtension);

        var warning = diagnostics.Single();
        Assert.AreEqual("RDC31005", warning.Code?.String);
        Assert.AreEqual(DiagnosticSeverity.Warning, warning.Severity);
        StringAssert.Contains(warning.Message, "GameForm");
        StringAssert.Contains(warning.Message, HostsError);
        Assert.AreEqual((0, 0), (warning.Range.Start.Line, warning.Range.Start.Character));
        Assert.IsEmpty(_asked.Where(payload => payload.ModuleName == "GameForm"), "no analyzer is asked of a module that is not loaded");
    }

    // the same module, which the host has not been sent the code of yet: it is analyzed as it is.
    [TestMethod]
    [DataRow("GameForm.frm", true, DisplayName = "a form")]
    [DataRow("Helpers.bas", false, DisplayName = "a standard module")]
    public async Task AModuleTheHostHasNotRefused_IsAnalyzedAsItIs(string file, bool isForm)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        WorkspaceHas(file, isForm ? FormText(name) : ModuleText(name), isForm ? MSFormsForm(name) : null, "MSForms");

        var diagnostics = await DiagnosedAsync();

        Assert.AreEqual(1, _asked.Count(payload => payload.ModuleName == name), "the analyzers are asked of it");
        Assert.IsFalse(CodesOf(diagnostics).Contains("RDC31005"), "it was not refused");
        Assert.IsTrue(CodesOf(diagnostics).Any(code => code != "RDC31005"), "what the analyzers found is told: " + string.Join(", ", CodesOf(diagnostics)));
    }

    // a module another module of the workspace has the name of is not the one the host refused.
    [TestMethod]
    public async Task AnotherModuleTheHostRefused_IsNoRefusalOfThisOne()
    {
        WorkspaceHas("Helpers.bas", ModuleText("Helpers"), null);
        HostRefused("GameForm", HostsError);

        var diagnostics = await DiagnosedAsync();

        Assert.AreEqual(1, _asked.Count(payload => payload.ModuleName == "Helpers"));
        Assert.IsFalse(CodesOf(diagnostics).Contains("RDC31005"));
    }

    [TestMethod]
    [DataRow(AnalysisPhase.Static, true)]
    [DataRow(AnalysisPhase.Runtime, false)]
    public async Task TheWarningThatAModuleWasNotLoaded_IsToldOnceByTheStaticPhase(AnalysisPhase phase, bool told)
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"), "MSForms");
        HostRefused("GameForm", HostsError);

        var diagnostics = await DiagnosedAsync(phase: phase);

        Assert.AreEqual(told, CodesOf(diagnostics).Contains("RDC31005"), string.Join(", ", CodesOf(diagnostics)));
    }

    [TestMethod]
    public async Task TheWarningThatAModuleWasNotLoaded_IsNotToldWhenItsCodeIsDisabled()
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"), "MSForms");
        HostRefused("GameForm", HostsError);

        Assert.IsEmpty(await DiagnosedAsync(disabled: Disabling("RDC31005")));
    }

    // what the project's own modules are told of a module the host did not load: it is not among them.
    [TestMethod]
    public async Task AModuleTheHostRefused_IsNotAmongTheModulesTheProjectAnalyzersAreGiven()
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"), "MSForms");
        _orchestration.Extensions.Returns([]);
        var sut = new DocumentDiagnosticsService(_documents, _parsing, _orchestration, _symbols, new WorkspaceRefresh(TimeSpan.Zero),
            NullLogger<DocumentDiagnosticsService>.Instance, projects: _projects);

        var before = await sut.ProjectModulesAsync(AnalysisPhase.Static, CancellationToken.None);
        HostRefused("GameForm", HostsError);
        var after = await sut.ProjectModulesAsync(AnalysisPhase.Static, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "GameForm" }, before.SelectMany(project => project.Modules).Select(module => module.ModuleName).ToArray());
        Assert.IsEmpty(after.SelectMany(project => project.Modules));
    }

    // RDC01007 of a form: the library its designer says its class is of is not among the project's references.
    [TestMethod]
    [DataRow("MSForms", "GameForm.frm", true, DisplayName = "a UserForm, and no reference to MSForms")]
    [DataRow("VB", "GameForm.frm", false, DisplayName = "a Visual Basic 6.0 form, and no reference to VB")]
    public async Task AFormTheHostRefused_OfALibraryTheProjectDoesNotReference_SaysSo_WithTheFixThatReferencesIt(string library, string file, bool isUserForm)
    {
        WorkspaceHas(file, FormText("GameForm"), isUserForm ? MSFormsForm("GameForm") : VisualBasicForm("GameForm"));
        HostRefused("GameForm", HostsError);

        var diagnostics = await DiagnosedAsync();

        CollectionAssert.AreEqual(new[] { "RDC01007", "RDC31005" }, CodesOf(diagnostics));
        var missing = diagnostics.Single(diagnostic => diagnostic.Code?.String == "RDC01007");
        Assert.AreEqual(DiagnosticSeverity.Error, missing.Severity);
        StringAssert.Contains(missing.Message, "GameForm");
        StringAssert.Contains(missing.Message, library);
        var fix = DiagnosticFixes.Of(missing)?.Project;
        Assert.IsNotNull(fix);
        CollectionAssert.AreEqual(new[] { ProjectChange.AddReference(library) }, fix.Changes.ToArray());
        StringAssert.Contains(fix.Title, library);
    }

    [TestMethod]
    [DataRow("MSForms", DisplayName = "MSForms, as the project names it")]
    [DataRow("msforms", DisplayName = "MSForms, in another case")]
    public async Task AFormTheHostRefused_OfALibraryTheProjectReferences_IsNotToldToReferenceIt(string reference)
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"), reference);
        HostRefused("GameForm", HostsError);

        CollectionAssert.AreEqual(new[] { "RDC31005" }, CodesOf(await DiagnosedAsync()));
    }

    // not refused: the host has the form, and says what is wrong with it.
    [TestMethod]
    public async Task AFormTheHostDidNotRefuse_IsNotToldToReferenceItsLibrary()
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"));

        Assert.IsFalse(CodesOf(await DiagnosedAsync()).Contains("RDC01007"));
    }

    [TestMethod]
    public async Task AModuleWithNoDesigner_TheHostRefused_IsToldNothingOfALibrary()
    {
        WorkspaceHas("Helpers.bas", ModuleText("Helpers"), null);
        HostRefused("Helpers", HostsError);

        CollectionAssert.AreEqual(new[] { "RDC31005" }, CodesOf(await DiagnosedAsync()));
    }

    [TestMethod]
    public async Task TheFindingThatAFormsLibraryIsNotReferenced_IsNotToldWhenItsCodeIsDisabled()
    {
        WorkspaceHas("GameForm.frm", FormText("GameForm"), MSFormsForm("GameForm"));
        HostRefused("GameForm", HostsError);

        CollectionAssert.AreEqual(new[] { "RDC31005" }, CodesOf(await DiagnosedAsync(disabled: Disabling("RDC01007"))));
    }

    // the messages are the workspace's resources, in English and in French: each is translated, and a translation has the places the wording fills.
    [TestMethod]
    [DataRow("ModuleNotLoaded")]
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
