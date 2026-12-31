using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Handlers;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.Tests.Diagnostics;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The pull of an RDForms form's document (<c>.xaml</c>), which is not a module: the names of its controls, of the text as it is open or saved.
/// </summary>
[TestClass]
public sealed class FormDocumentDiagnosticsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-form-document-ws");
    private static readonly DocumentUri Form = DocumentUri.From(Path.Combine(Root, "Board.xaml"));

    private static string Text(string control)
        => $"<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Board\">\n  <CommandButton Name=\"{control}\" />\n</Form>\n";

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IPlatformOrchestrationService _orchestration = Substitute.For<IPlatformOrchestrationService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly OpenFormDocuments _open = new(NullLogger<OpenFormDocuments>.Instance);
    private readonly WorkspaceRefresh _refresh = new(TimeSpan.Zero);
    private readonly DocumentDiagnosticsService _sut;
    private readonly IRDCoreClientApp _core;

    public FormDocumentDiagnosticsTests()
    {
        var module = new WorkspaceDocument("Board.rdform", Root, "Attribute VB_Name = \"Board\"\r\n");
        _documents.TryGetModule(Arg.Any<Uri>(), out Arg.Any<WorkspaceDocument>()!).Returns(call =>
        {
            call[1] = module;
            return DocumentUri.From(call.Arg<Uri>()) == module.Id.Uri;
        });
        ModuleIsReadWith(Text("Command1"));
        _core = Extension(isCore: true);
        var other = Extension(isCore: false);
        _orchestration.Extensions.Returns([other, _core]);
        _sut = new DocumentDiagnosticsService(_documents, _parsing, _orchestration, Substitute.For<ISymbolSyncService>(), _refresh,
            NullLogger<DocumentDiagnosticsService>.Instance, openForms: _open);
    }

    // the form's module, parsed with the form as that text is.
    private void ModuleIsReadWith(string text)
        => _parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(new ModuleParseResult { Designer = FormXamlDocumentReader.DescriptorOf(text) });

    // the client's text, as the module is read again with it.
    private void OpenIs(string text)
    {
        _open.Opened(Form, text, 1);
        ModuleIsReadWith(text);
    }

    // an extension that runs every analyzer of the core one.
    private static IRDCoreClientApp Extension(bool isCore)
    {
        var handler = new DiagnoseDocumentHandler(new DiagnosticFactory(), EveryAnalyzer.All, NullLogger<DiagnoseDocumentHandler>.Instance);
        var app = Substitute.For<IRDCoreClientApp>();
        app.ExtensionInfo.Returns(new ExtensionInfo
        {
            Name = "Extension.exe",
            Title = isCore ? "RDCore.Diagnostics" : "Other",
            Version = new Version(1, 0),
            Publisher = "publisher",
            PublisherWebUrl = "https://example.test",
            Description = "desc",
            FileHash = "hash",
            Capabilities = [new PlatformExtensionServerCapability(nameof(DiagnoseDocument))],
            DiagnosticPrefix = "RDC",
            IsCoreExtension = isCore,
        });
        app.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        app.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(Arg.Any<DiagnoseDocumentParams>(), Arg.Any<CancellationToken>())
            .Returns(call => handler.Handle(call.Arg<DiagnoseDocumentParams>(), CancellationToken.None));
        return app;
    }

    private int Asked => _core.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IRDCoreClientApp.SendRequestAsync));

    private Task<DocumentDiagnosticsResult> PullAsync(string? previous = null) => _sut.GetAsync(Form.ToUri(), previous, CancellationToken.None);

    // every analyzer runs, and the core extension alone is asked: nothing is said of the code the document does not have, nor twice.
    [TestMethod]
    public async Task TheControlsOfASavedForm_AreReported_InItsDocument()
    {
        var finding = Assert.ContainsSingle((await PullAsync()).Diagnostics);

        Assert.AreEqual("RDC01001", finding.Code?.String);
        Assert.AreEqual(new OmniSharp.Extensions.LanguageServer.Protocol.Models.Range(1, 23, 1, 31), finding.Range);
    }

    [TestMethod]
    public async Task AControlNamedInTheOpenForm_IsNoLongerReported_BeforeItIsSaved()
    {
        var saved = await PullAsync();
        OpenIs(Text("BuyButton"));

        var open = await PullAsync(saved.ResultId);

        Assert.HasCount(1, saved.Diagnostics);
        Assert.IsFalse(open.Unchanged);
        Assert.IsEmpty(open.Diagnostics);
    }

    [TestMethod]
    public async Task AChangeOfAnotherDocument_AsksNothingAboutTheForm_AndAChangeOfTheSettingsDoes()
    {
        var first = await PullAsync();
        _refresh.Changed();

        Assert.IsTrue((await PullAsync(first.ResultId)).Unchanged);
        Assert.AreEqual(1, Asked);

        _sut.Forget();
        Assert.HasCount(1, (await PullAsync(first.ResultId)).Diagnostics);
        Assert.AreEqual(2, Asked);
    }

    // the module keeps the last form there was, whose names are elsewhere in the text that is open.
    [TestMethod]
    public async Task ATextThatIsNotAFormYet_HasNoFindings_AndIsLookedAtAgain()
    {
        _open.Opened(Form, "<Button\n" + Text("Command1"), 1);

        var typing = await PullAsync();
        OpenIs(Text("Command1"));

        Assert.IsEmpty(typing.Diagnostics);
        Assert.HasCount(1, (await PullAsync(typing.ResultId)).Diagnostics);
    }

    // an answer of a text that is gone would leave its findings on the new one.
    [TestMethod]
    public async Task AnEditWhileTheFormIsRead_EndsThePull()
    {
        _core.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(Arg.Any<DiagnoseDocumentParams>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _open.Opened(Form, Text("BuyButton"), 1);
                return new DiagnoseDocumentResult { Diagnostics = [], SourceVersion = 0 };
            });

        await Assert.ThrowsAsync<RpcErrorException>(() => PullAsync());
    }

    [TestMethod]
    public async Task AnExtensionThatDoesNotAnswer_IsAskedAgain()
    {
        _core.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(Arg.Any<DiagnoseDocumentParams>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<DiagnoseDocumentResult>(new IOException()));

        var failed = await PullAsync();
        _ = await PullAsync(failed.ResultId);

        Assert.AreEqual(2, Asked);
    }

    [TestMethod]
    public async Task ADocumentOfNoForm_HasNoFindings()
    {
        Assert.IsEmpty((await _sut.GetAsync(DocumentUri.From(Path.Combine(Root, "Window.xaml")).ToUri(), null, CancellationToken.None)).Diagnostics);
        Assert.AreEqual(0, Asked);
    }
}
