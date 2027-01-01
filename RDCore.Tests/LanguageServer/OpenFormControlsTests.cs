using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The controls the code of an RDForms form knows are those of its document as the client has it open, saved or not.
/// </summary>
[TestClass]
public sealed class OpenFormControlsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-open-form-ws");
    private static readonly Uri Module = new(Path.Combine(Root, "Form1.rdform"));
    private static readonly Uri Other = new(Path.Combine(Root, "Program.bas"));
    private static readonly Uri Document = new(Path.Combine(Root, "Form1.xaml"));

    private const string Code = "Attribute VB_Name = \"Form1\"\r\nOption Explicit\r\n";
    private const string Saved = "<TextBox Name=\"Text1\" Left=\"0\" />";

    public required TestContext TestContext { get; init; }

    private readonly MockFileSystem _files = new();
    private readonly OpenFormDocuments _openForms = new(NullLogger<OpenFormDocuments>.Instance);
    private readonly IRDCoreClientApp _parser = Substitute.For<IRDCoreClientApp>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();
    private readonly IWorkspaceRefresh _refresh = Substitute.For<IWorkspaceRefresh>();
    private readonly DocumentStateProvider _states = new(NullLogger<DocumentStateProvider>.Instance);
    private readonly WorkspaceDocumentService _documents;
    private readonly ParsingClientService _parsing;
    private readonly DocumentLifecycleService _sut;

    [ClassInitialize]
    public static void RegisterTheFormReader(TestContext _) => FormDesigner.Register(FormXamlDocumentReader.Instance);

    public OpenFormControlsTests()
    {
        _parser.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>())
            .Returns(call => PlatformJsonEnvelope.Of(new ModuleParser().Parse(call.Arg<ParseDocumentParams>().DocumentUri!, call.Arg<ParseDocumentParams>().Fragment!)));
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.ParsingService.Returns(_parser);
        _symbols.SyncWorkspaceAsync(Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(true);

        _documents = new WorkspaceDocumentService(_states, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File, openForms: _openForms);
        _documents.Initialize(Root);
        _parsing = new ParsingClientService(orchestration, _documents, NullLogger<ParsingClientService>.Instance);
        _sut = new DocumentLifecycleService(_documents, _parsing, _symbols, Substitute.For<IDocumentDiagnosticsService>(), Substitute.For<IDiagnosticsPublisher>(),
            _refresh, NullLogger<DocumentLifecycleService>.Instance, TimeSpan.Zero);
    }

    private static string Form(string controls)
        => $"<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n  {controls}\n</Form>\n";

    // the form as it is once the workspace is loaded and the client has its document open, and its module too or not.
    private async Task LoadAsync(bool isModuleOpen = false)
    {
        _files.AddFile(Module.LocalPath, new MockFileData(Code));
        _files.AddFile(Document.LocalPath, new MockFileData(Form(Saved)));
        _files.AddFile(Other.LocalPath, new MockFileData("Attribute VB_Name = \"Program\"\r\n"));
        TextDocumentIdentifier[] modules = [new(Module), new(Other)];
        _states.Initialize(modules);
        foreach (var id in modules)
        {
            Assert.IsTrue(await _documents.TryLoadAsync(id));
        }

        await _parsing.ParseWorkspaceAsync(CancellationToken.None);
        if (isModuleOpen)
        {
            _sut.Opened(Module, Code, 1);
            await _sut.WhenRefreshedAsync(Module);
        }

        await OpenAsync(Form(Saved));
        _symbols.ClearReceivedCalls();
        _refresh.ClearReceivedCalls();
        _parser.ClearReceivedCalls();
    }

    private async Task OpenAsync(string text)
    {
        _openForms.Opened(DocumentUri.From(Document), text, 1);
        _sut.FormDocumentChanged(Document);
        await _sut.WhenRefreshedAsync(Module);
    }

    private async Task EditAsync(int version, string text)
    {
        _openForms.Changed(DocumentUri.From(Document), version, [new TextDocumentContentChangeEvent { Text = text }]);
        _sut.FormDocumentChanged(Document, isEdit: true);
        await _sut.WhenRefreshedAsync(Module);
    }

    private ModuleParseResult Parse()
    {
        Assert.IsTrue(_parsing.TryGetCached(Module, out var parse));
        return parse;
    }

    private string Controls() => string.Join(", ", Parse().Designer!.DeclaredControls().Select(control => $"{control.Class.Name} {control.Name}"));

    private int Parses => _parser.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IRDCoreClientApp.SendRequestAsync));

    // an edit of the document waits for another one, and a pull of its diagnostics for neither: they are of the module's form.
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task WhatWaitsForTheDocument_WaitsForItsModule()
    {
        await LoadAsync();
        var sut = new DocumentLifecycleService(_documents, _parsing, _symbols, Substitute.For<IDocumentDiagnosticsService>(), Substitute.For<IDiagnosticsPublisher>(),
            _refresh, NullLogger<DocumentLifecycleService>.Instance, TimeSpan.FromHours(1), (_, token) => Task.Delay(Timeout.Infinite, token));
        _openForms.Changed(DocumentUri.From(Document), 2, [new TextDocumentContentChangeEvent { Text = Form("<TextBox Name=\"Renamed\" />") }]);
        sut.FormDocumentChanged(Document, isEdit: true);

        await sut.WhenSyncedAsync(Document, TestContext.CancellationToken);

        Assert.AreEqual("TextBox Renamed", Controls());
    }

    // what changes what the form declares is told to the other modules, as a change of a module's text is; what does not, such as a move, is the form's alone.
    [TestMethod]
    [DataRow(Saved + "<ListBox Name=\"List1\" />", "TextBox Text1, ListBox List1", true, false, DisplayName = "added")]
    [DataRow(Saved + "<ListBox Name=\"List1\" />", "TextBox Text1, ListBox List1", true, true, DisplayName = "added, the module open")]
    [DataRow("<TextBox Name=\"Renamed\" />", "TextBox Renamed", true, true, DisplayName = "renamed")]
    [DataRow("<Label Name=\"Text1\" />", "Label Text1", true, true, DisplayName = "another class")]
    [DataRow("", "", true, true, DisplayName = "deleted")]
    [DataRow("<TextBox Name=\"Text1\" Left=\"12\" />", "TextBox Text1", false, true, DisplayName = "moved")]
    public async Task AControlEditedInTheOpenDocument_IsTheModulesAtOnce_AndTheParserIsNotAsked(string edited, string expected, bool told, bool isModuleOpen)
    {
        await LoadAsync(isModuleOpen);
        var tree = Parse().SyntaxTree;

        await EditAsync(2, Form(edited));

        Assert.AreEqual(expected, Controls());
        Assert.AreSame(tree, Parse().SyntaxTree);
        Assert.AreEqual(0, Parses, "the text of the module is what it was");
        await _symbols.Received(told ? 1 : 0).SyncDocumentAsync(Module, Arg.Any<CancellationToken>());
        await _symbols.Received(told ? 1 : 0).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true, onlyAffected: true);
        _refresh.Received(told ? 1 : 0).Changed();
        _symbols.Received(1).Defer(Module);
    }

    // the text of the module is brought to the host whatever happens to the form meanwhile: here a control is moved before the edit was.
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AControlMoved_WhileAnEditOfTheCodeIsBroughtToTheHost_LeavesTheEditToTheNextRefresh()
    {
        await LoadAsync(isModuleOpen: true);
        var isFirst = true;
        _symbols.SyncDocumentAsync(Module, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (isFirst)
            {
                isFirst = false;
                _openForms.Changed(DocumentUri.From(Document), 2, [new TextDocumentContentChangeEvent { Text = Form("<TextBox Name=\"Text1\" Left=\"12\" />") }]);
                _sut.FormDocumentChanged(Document, isEdit: true);
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            }
        });

        _ = _sut.Changed(Module, 2, [new TextDocumentContentChangeEvent { Text = Code + "' a comment\r\n" }]);
        await RefreshedAsync();

        await _symbols.Received(2).SyncDocumentAsync(Module, Arg.Any<CancellationToken>());
    }

    // a program that waits is told of every edit as it is made: what of it is not applied is shown while it waits.
    [TestMethod]
    public async Task AControlMoved_WhileAProgramWaits_IsToldToTheHostAtOnce()
    {
        await LoadAsync();
        var editStatus = Substitute.For<IEditStatusMonitor>();
        editStatus.Current.Returns(new DebugEditStatusResult { Suspended = true });
        var sut = new DocumentLifecycleService(_documents, _parsing, _symbols, Substitute.For<IDocumentDiagnosticsService>(),
            Substitute.For<IDiagnosticsPublisher>(), _refresh, NullLogger<DocumentLifecycleService>.Instance, TimeSpan.Zero, editStatus: editStatus);

        _openForms.Changed(DocumentUri.From(Document), 2, [new TextDocumentContentChangeEvent { Text = Form("<TextBox Name=\"Text1\" Left=\"12\" />") }]);
        sut.FormDocumentChanged(Document, isEdit: true);
        await sut.WhenRefreshedAsync(Module);

        await _symbols.Received(1).SyncDocumentAsync(Module, Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task WhatRunsAfterAnEdit_WaitsForTheHostToHaveTheFormsThatChanged()
    {
        await LoadAsync();
        await EditAsync(2, Form("<TextBox Name=\"Text1\" Left=\"12\" />"));
        await _symbols.DidNotReceive().SyncDeferredAsync(Arg.Any<CancellationToken>());

        await _sut.WhenAllLoadedAsync(CancellationToken.None);

        await _symbols.Received(1).SyncDeferredAsync(Arg.Any<CancellationToken>());
    }

    // a control is added and double-clicked: its code opens while the host is being told of it, and the other modules are told all the same.
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task TheModuleOpened_WhileTheHostIsToldOfAnAddedControl_IsStillToldToTheOthers()
    {
        await LoadAsync();
        var isFirst = true;
        _symbols.SyncDocumentAsync(Module, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (isFirst)
            {
                isFirst = false;
                _sut.Opened(Module, Code, 1);
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            }
        });

        _openForms.Changed(DocumentUri.From(Document), 2, [new TextDocumentContentChangeEvent { Text = Form(Saved + "<ListBox Name=\"List1\" />") }]);
        _sut.FormDocumentChanged(Document, isEdit: true);
        await RefreshedAsync();

        Assert.AreEqual("TextBox Text1, ListBox List1", Controls());
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true, onlyAffected: true);
    }

    // a refresh that another supersedes ends first: the last one is waited for.
    private async Task RefreshedAsync()
    {
        for (Task? last = null; _sut.WhenRefreshedAsync(Module) is var current && current != last; last = current)
        {
            await current.WaitAsync(TestContext.CancellationToken);
        }
    }

    // an editor that starts again opens what it had not saved: the other modules were told of the form as it is on disk.
    [TestMethod]
    public async Task ADocumentOpenedWithWhatWasNotSaved_IsToldToTheOtherModules()
    {
        await LoadAsync();
        _openForms.Closed(DocumentUri.From(Document));
        var fresh = new DocumentLifecycleService(_documents, _parsing, _symbols, Substitute.For<IDocumentDiagnosticsService>(),
            Substitute.For<IDiagnosticsPublisher>(), _refresh, NullLogger<DocumentLifecycleService>.Instance, TimeSpan.Zero);

        _openForms.Opened(DocumentUri.From(Document), Form("<ListBox Name=\"List1\" />"), 1);
        fresh.FormDocumentChanged(Document);
        await fresh.WhenRefreshedAsync(Module);

        Assert.AreEqual("ListBox List1", Controls());
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true, onlyAffected: true);
    }

    [TestMethod]
    public async Task AnEditOfAnotherModule_ReadsNoForm()
    {
        await LoadAsync();
        _sut.Opened(Other, "Attribute VB_Name = \"Program\"\r\n", 1);
        await _sut.WhenRefreshedAsync(Other);
        var form = Parse();

        _ = _sut.Changed(Other, 2, [new TextDocumentContentChangeEvent { Text = "Attribute VB_Name = \"Program\"\r\nPublic A As Long\r\n" }]);
        await _sut.WhenRefreshedAsync(Other);

        Assert.AreSame(form, Parse());
    }

    // a text with a half typed tag is not a form: its controls are the last ones, not none.
    [TestMethod]
    public async Task ATextThatIsNoForm_KeepsTheControlsOfTheLastOneThatWas()
    {
        await LoadAsync();
        await EditAsync(2, Form(Saved + "<ListBox Name=\"List1\" />"));

        await EditAsync(3, Form(Saved + "<ListBox Name=\"List1\" /><"));

        Assert.AreEqual("TextBox Text1, ListBox List1", Controls());

        _sut.Opened(Module, Code, 1);
        await _sut.WhenRefreshedAsync(Module);
        Assert.AreEqual("TextBox Text1, ListBox List1", Controls(), "the module opened");

        await _sut.ClosedAsync(Module);
        await _sut.WhenRefreshedAsync(Module);
        Assert.AreEqual("TextBox Text1, ListBox List1", Controls(), "the module closed");
    }

    [TestMethod]
    public async Task ADocumentClosedUnsaved_HasTheControlsOfTheFileAgain()
    {
        await LoadAsync();
        await EditAsync(2, Form(string.Empty));
        Assert.AreEqual(string.Empty, Controls());

        _openForms.Closed(DocumentUri.From(Document));
        _sut.FormDocumentChanged(Document);
        await _sut.WhenRefreshedAsync(Module);

        Assert.AreEqual("TextBox Text1", Controls());
    }

    // the module read from disk, or edited, while its document is open and not saved.
    [TestMethod]
    public async Task TheModuleItself_OpenedAndEdited_HasTheControlsOfTheOpenDocument()
    {
        await LoadAsync();
        await EditAsync(2, Form("<ListBox Name=\"List1\" />"));

        _sut.Opened(Module, Code, 1);
        await _sut.WhenRefreshedAsync(Module);
        Assert.AreEqual("ListBox List1", Controls());

        _ = _sut.Changed(Module, 2, [new TextDocumentContentChangeEvent { Text = Code + "Private A As Long\r\n" }]);
        await _sut.WhenRefreshedAsync(Module);
        Assert.AreEqual("ListBox List1", Controls());

        await _sut.ClosedAsync(Module);
        await _sut.WhenRefreshedAsync(Module);
        Assert.AreEqual("ListBox List1", Controls());
    }
}
