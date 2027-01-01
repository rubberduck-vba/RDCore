using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using System.IO.Pipelines;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Serialization;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Workspace;
using OmniSharp.Extensions.LanguageServer.Server;
using RDCore.LanguageServer.Assistant;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Server.Handlers.Workspace;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Commands;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Workspace;
using OmniSharpLanguageServer = OmniSharp.Extensions.LanguageServer.Server.LanguageServer;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <c>rdcore.portForm</c>: the edit the client is asked to apply, what is checked before it is sent, and what the user is told after it.
/// </summary>
[TestClass]
public sealed class PortFormCommandTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-port-form-ws");
    private static readonly Encoding Windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    // the VB library, as RDForms describes it: no file is read.
    private static readonly ConcurrentDictionary<string, IReadOnlyList<Symbol>> Libraries = [];

    private static readonly string Module = Lines("Attribute VB_Name = \"{0}\"", "Public Sub Place{0}()", "    Board.cmdOK.Left = 120", "End Sub");

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IClientEdits _client = Substitute.For<IClientEdits>();
    private readonly ILanguageServerFacade _server = Substitute.For<ILanguageServerFacade>();
    private MockFileSystem _files = new();
    private readonly List<WorkspaceDocument> _held = [];
    private readonly List<WorkspaceEdit> _sent = [];
    private Func<ApplyWorkspaceEditResponse> _answer = () => new ApplyWorkspaceEditResponse { Applied = true };
    private int _codePage = ModuleFileText.DefaultAnsiCodePage;
    private SupportedLanguage _language = SupportedLanguages.RDVBA;
    private readonly IWorkspaceProjects _projects = OneProject.Registry();

    public PortFormCommandTests()
    {
        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns(_ => [.. _held]);
        _client.Capabilities.Returns(Client());
        _client.ApplyAsync(Arg.Any<string>(), Arg.Any<WorkspaceEdit>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _sent.Add(call.Arg<WorkspaceEdit>());
            return _answer();
        });
    }

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // a form with a line the port rewrites, and the statements of a procedure that is given any object.
    private static string Board(params string[] statements) => Lines([
        "VERSION 5.00",
        "Begin VB.Form Board ",
        "   Caption         =   \"\u00c9t\u00e9\"",
        "   Begin VB.CommandButton cmdOK ",
        "      Height          =   330",
        "   End",
        "End",
        "Attribute VB_Name = \"Board\"",
        "Attribute VB_PredeclaredId = True",
        "Option Explicit",
        "Private Sub cmdOK_Click()",
        "    cmdOK.Left = 120",
        "End Sub",
        "Private Sub Place(ByVal target As Object, ByVal edge As Long)",
        .. statements.Select(statement => $"    {statement}"),
        "End Sub"]);

    // what the client says it can do: as VS Code, it undoes the text of an edit that fails, and not its files.
    internal static ClientCapabilities Client(bool applies = true, bool tellsOfRenames = true, params ResourceOperationKind[] but) => new()
    {
        Workspace = new WorkspaceClientCapabilities
        {
            ApplyEdit = applies,
            WorkspaceEdit = new WorkspaceEditCapability
            {
                DocumentChanges = true,
                ResourceOperations = new Container<ResourceOperationKind>(
                    new[] { ResourceOperationKind.Create, ResourceOperationKind.Rename, ResourceOperationKind.Delete }.Except(but)),
                FailureHandling = FailureHandlingKind.TextOnlyTransactional,
            },
            FileOperations = new FileOperationsWorkspaceClientCapabilities { DidRename = tellsOfRenames },
        },
    };

    // a document of the project, and its file: the bytes given, or the text as Office writes it.
    private void Hold(string name, string text, int version = 1, bool open = true, bool saved = true, byte[]? file = null,
        Func<ModuleParseResult, ModuleParseResult>? parsed = null, byte[]? companion = null, params string[] projects)
    {
        var document = new WorkspaceDocument(name, Root, text, version) { IsDirty = !saved, Companion = companion, Projects = [Root, .. projects] };
        var uri = document.Id.Uri.ToUri();
        var parse = new ModuleParser().Parse(uri, text) with { Designer = FormDesigner.Read(name, text, companion, out _) };
        _held.Add(document);
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        _documents.IsOpen(document.Id).Returns(open);
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parsed is null ? parse : parsed(parse)));
        _files.AddFile(Path.Combine(Root, name), new MockFileData(file ?? Windows1252.GetBytes(text)));
    }

    private PortFormCommand Sut(IClientEdits? client = null, ILanguageServerFacade? server = null)
    {
        var options = Options.Create(new SdkAppOptions
        {
            Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = _language.Id }, Environment = new SdkEnvironmentOptions { AnsiCodePage = _codePage },
        });
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => Libraries.GetOrAdd(call.Arg<Uri>().AbsoluteUri, _ => [.. new LibrarySymbolProvider(call.Arg<Uri>(),
            ReferencedLibraries.Load(PlatformLibraries.With(new InMemoryLibrarySource()), ["VB"], [StandardLibrary.LibraryName]), true).ProvideSymbols()]));
        var rename = new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options), libraries, options,
            NullLogger<RenameService>.Instance, _projects);
        return new PortFormCommand(rename, client ?? _client, _files, options, server ?? _server, new LspSerializer(), NullLogger<PortFormCommand>.Instance);
    }

    private static JArray Named(string file) => new(DocumentUri.From(Path.Combine(Root, file)).ToString());

    private Task<JToken?> PortAsync(string file = "Board.frm")
        => Sut().ExecuteAsync(Named(file), Substitute.For<IServerCommandContext>(), CancellationToken.None);

    private async Task<string> RefusalAsync(string file = "Board.frm")
        => (await Assert.ThrowsExactlyAsync<ServerCommandRefusedException>(() => PortAsync(file))).Message;

    private T[] Told<T>() => [.. _server.Window.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<T>()];

    private static string FileOf(DocumentUri uri) => Path.GetFileName(uri.GetFileSystemPath());

    [TestMethod]
    public async Task TheClientIsSentThePort_WithTheVersionOfEachModuleItHasOpen()
    {
        Hold("Board.frm", Board(), version: 3);
        Hold("Module1.bas", string.Format(Module, "Module1"), version: 7);
        Hold("Module2.bas", string.Format(Module, "Module2"), version: 9, open: false);

        _ = await PortAsync();

        var changes = _sent.Single().DocumentChanges!.ToArray();
        Assert.IsTrue(changes[1].IsRenameFile);
        Assert.AreEqual("Board.frm", FileOf(changes[1].RenameFile!.OldUri));
        Assert.AreEqual("Board.rdform", FileOf(changes[1].RenameFile!.NewUri));
        Assert.AreEqual("Board.xaml", FileOf(changes.Single(change => change.IsCreateFile).CreateFile!.Uri));
        var edited = changes.Where(change => change.IsTextDocumentEdit).Select(change => change.TextDocumentEdit!).ToArray();
        CollectionAssert.AreEquivalent(
            new (string, int?)[] { ("Board.frm", 3), ("Board.rdform", null), ("Board.xaml", null), ("Module1.bas", 7), ("Module2.bas", null) },
            edited.Select(each => (FileOf(each.TextDocument.Uri), each.TextDocument.Version)).ToArray());
        foreach (var module in edited.Where(each => FileOf(each.TextDocument.Uri).EndsWith(".bas", StringComparison.Ordinal)))
        {
            Assert.AreEqual("8", module.Edits.Single().NewText, "120 twips are 8 pixels");
        }
    }

    // the unit of VB.Screen is the project's: pixels in RD-VBA, and what a Visual Basic 6.0 project's file says.
    [TestMethod]
    [DataRow(null, null, false, DisplayName = "RD-VBA")]
    [DataRow("Boats.vbp", ProjectScreenUnit.Pixels, false, DisplayName = "VB6, its file says pixels")]
    [DataRow("Boats.vbp", null, true, DisplayName = "VB6, its file says nothing")]
    public async Task TheCodeOfThePort_IsInTheUnitOfTheProject(string? source, ProjectScreenUnit? unit, bool isConverted)
    {
        Hold("Board.frm", Board("Me.Left = (Screen.Width - Me.Width) / 2"));
        var project = new ProjectFile(Root, new RDCoreProject { Name = "Boats", SourceProject = source, ScreenUnit = unit });
        _projects.Projects.Returns([new WorkspaceProject(Root, project)]);

        _ = await PortAsync();

        var written = _sent.Single().DocumentChanges!.Where(change => change.IsTextDocumentEdit).Select(change => change.TextDocumentEdit!)
            .Where(edit => FileOf(edit.TextDocument.Uri) == "Board.rdform").SelectMany(edit => edit.Edits).Select(edit => edit.NewText).ToArray();
        // the button's own 120 twips are 8 pixels in every project.
        CollectionAssert.Contains(written, "8");
        Assert.AreEqual(isConverted, written.Any(text => text.Contains("CSng(", StringComparison.Ordinal)), string.Join(" || ", written));
    }

    private static readonly string Two = Path.Combine(Path.GetTempPath(), "rdcore-port-form-ws-two");

    private static WorkspaceProject ProjectAt(string root, string name, bool isVB6, ProjectScreenUnit? unit = null)
        => new(root, new ProjectFile(root, new RDCoreProject { Name = name, SourceProject = isVB6 ? $"{name}.vbp" : null, ScreenUnit = unit }));

    // a file that two projects list has one text, which cannot be right in two units.
    [TestMethod]
    [DataRow("Board.frm", "UnitOfAnotherProject", DisplayName = "the form")]
    [DataRow("Shared.bas", "UnitOfASharedModule", DisplayName = "a module that reads the screen")]
    public async Task AFileThatAProjectInAnotherUnitLists_IsNotWrittenAgain(string shared, string refusal)
    {
        string[] ofTwo(string file) => file == shared ? [Two] : [];
        Hold("Board.frm", Board(), projects: ofTwo("Board.frm"));
        Hold("Shared.bas", Lines("Attribute VB_Name = \"Shared\"", "Public Function Wide() As Long", "    Wide = Screen.Width", "End Function"),
            projects: ofTwo("Shared.bas"));
        _projects.Projects.Returns([ProjectAt(Root, "Boats", isVB6: true, ProjectScreenUnit.Pixels), ProjectAt(Two, "Two", isVB6: true)]);

        Assert.AreEqual(FormPorter.Format(refusal, [.. refusal == "UnitOfASharedModule" ? ["Shared.bas"] : Array.Empty<string>(), "Two"]), await RefusalAsync());
        Assert.IsEmpty(_sent);
    }

    // the workspace is in the language of its first project, which is not the second one's.
    [TestMethod]
    public async Task AFormOfAnRDVBAProjectBesideAVB6One_IsPortedInPixels()
    {
        _language = SupportedLanguages.VB6;
        _documents.WorkspaceRoot.Returns(Two);
        Hold("Board.frm", Board("Me.Left = (Screen.Width - Me.Width) / 2"));
        _projects.Projects.Returns([ProjectAt(Two, "Two", isVB6: true), ProjectAt(Root, "Boats", isVB6: false)]);

        _ = await PortAsync();

        var written = _sent.Single().DocumentChanges!.Where(change => change.IsTextDocumentEdit).SelectMany(change => change.TextDocumentEdit!.Edits);
        Assert.IsFalse(written.Any(edit => edit.NewText.Contains("CSng(", StringComparison.Ordinal)));
    }

    // the form's code is edited as the .rdform's, which has no version: only an edit of the .frm, before its rename, says which text the port is of.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TheForm_IsNamedAtItsVersionBeforeItsRename_WhenTheClientHasItOpen(bool open)
    {
        Hold("Board.frm", Board(), version: 3, open: open);

        _ = await PortAsync();

        var before = _sent.Single().DocumentChanges!.TakeWhile(change => !change.IsRenameFile).Select(change => change.TextDocumentEdit!).ToArray();
        CollectionAssert.AreEqual(
            open ? new (string, int?)[] { ("Board.frm", 3) } : [], before.Select(each => (FileOf(each.TextDocument.Uri), each.TextDocument.Version)).ToArray());
        Assert.IsTrue(before.All(each => !each.Edits.Any()), "it changes nothing");
    }

    // a form whose .frx has the items of a list, at 0, and what is after them: a chart's data.
    private static readonly string BoardWithAFrx = Lines(
        "VERSION 5.00", "Begin VB.Form Board ", "   Begin VB.ListBox lstBoats ", "      List            =   \"Board.frx\":0000", "   End", "{0}End",
        "Attribute VB_Name = \"Board\"", "Option Explicit");

    private static byte[] ItemsOf(string item, int codePage)
    {
        var written = CodePageEncoding.Of(codePage).GetBytes(item);
        return [1, 0, 0, 0, (byte)written.Length, 0, .. written];
    }

    [TestMethod]
    public async Task TheTextsOfAFrx_AreReadInTheEnvironmentsCodePage()
    {
        _codePage = 1251;
        Hold("Board.frm", string.Format(BoardWithAFrx, string.Empty), companion: ItemsOf("Привет", 1251));

        _ = await PortAsync();

        var xaml = _sent.Single().DocumentChanges!.Single(change => change.TextDocumentEdit is { } edit && FileOf(edit.TextDocument.Uri) == "Board.xaml");
        StringAssert.Contains(xaml.TextDocumentEdit!.Edits.Single().NewText, "Привет");
    }

    [TestMethod]
    public async Task AFrxThatIsKept_IsAWarningOfThePort_ThatNamesItAndTheControl()
    {
        // a Label has no Palette: the port keeps the property as text, and its data stays in the .frx.
        const string label = "   Begin VB.Label lblNotes \r\n      Palette         =   \"Board.frx\":000B\r\n   End\r\n";
        Hold("Board.frm", string.Format(BoardWithAFrx, label), companion: [.. ItemsOf("Gulls", 1252), 1, 2, 3, 4]);

        var answer = await PortAsync();

        Assert.IsFalse(_sent.Single().DocumentChanges!.Any(change => change.IsDeleteFile));
        var warnings = Told<LogMessageParams>().Where(message => message.Type == MessageType.Warning).Select(message => message.Message).ToArray();
        Assert.IsTrue(warnings.Any(warning => warning.Contains("Board.frx", StringComparison.Ordinal) && warning.Contains("lblNotes", StringComparison.Ordinal)),
            string.Join(" || ", warnings));
        Assert.AreEqual(FormPortText.Ported("Board.frm", warnings.Length), Told<ShowMessageParams>().Single().Message, "it is counted");
        Assert.IsTrue(answer!["notices"]!.Any(notice => notice["code"]!.Value<string>() == "portForm.companionKept"));
    }

    // the .frx is cited in a folder that is a link to another machine. The workspace has no companion for the form, and not why: the port reads it again, which
    // refuses it, and does not ask for it after.
    [TestMethod]
    public async Task AFrxCitedThroughALinkToAnotherMachine_IsNeverAskedFor_AndTheWarningSaysItCannotBeRead()
    {
        var files = new GuardedFileSystem((Path.Combine(Root, "sub"), @"\\host.example\share\Linked"));
        _files = files;
        Hold("Dialog.frm", Lines("VERSION 5.00", "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Dialog ", "   Caption         =   \"Dialog\"",
            "   OleObjectBlob   =   \"sub/Dialog.frx\":0000", "End", "Attribute VB_Name = \"Dialog\"", "Option Explicit"));
        files.StartNoting();

        _ = await PortAsync("Dialog.frm");

        var warning = Assert.ContainsSingle(Told<LogMessageParams>().Where(message => message.Type == MessageType.Warning)).Message;
        StringAssert.EndsWith(warning, FormPorter.Format("UnreadableCompanion", "Dialog.frx", "Dialog.frm", "Dialog.rdform", "Dialog.xaml"));
        files.AssertNothingLeft();
    }

    [TestMethod]
    public async Task TheUserIsToldOnce_WithTheNumberOfWarnings_AndEachWarningIsLoggedWithItsLine()
    {
        Hold("Board.frm", Board("target.Left = edge", "target.Top = edge"));

        var answer = await PortAsync();

        var shown = Told<ShowMessageParams>().Single();
        Assert.AreEqual((MessageType.Warning, FormPortText.Ported("Board.frm", 2)), (shown.Type, shown.Message));
        var warnings = Told<LogMessageParams>().Where(message => message.Type == MessageType.Warning).Select(message => message.Message).ToArray();
        Assert.HasCount(2, warnings);
        // the lines of the .rdform, which starts at the form's Attribute VB_Name.
        StringAssert.StartsWith(warnings[0], FormPorter.Format("AtLine", "Board.rdform", "8", string.Empty));
        StringAssert.StartsWith(warnings[1], FormPorter.Format("AtLine", "Board.rdform", "9", string.Empty));
        var notices = answer!["notices"]!.Select(notice => notice["message"]!.Value<string>()!).ToArray();
        Assert.IsTrue(warnings.Zip(notices).All(pair => pair.First.EndsWith(pair.Second, StringComparison.Ordinal)), "the answer has the same warnings");
    }

    // each is refused before anything is sent, in its own words.
    [TestMethod]
    [DataRow("unsaved")]
    [DataRow("read in another encoding")]
    [DataRow("a split module")]
    [DataRow("a module with a syntax error")]
    [DataRow("a module with no tree")]
    [DataRow("a target that exists")]
    [DataRow("a control RDForms cannot show")]
    [DataRow("a class module")]
    [DataRow("a file of no project")]
    [DataRow("a file that is gone")]
    public async Task APortThatCannotBeMadeWhole_IsRefused_AndNothingIsSent(string why)
    {
        var form = Board();
        var module = string.Format(Module, "Module1");
        var asked = "Board.frm";
        string? expected = null;
        switch (why)
        {
            case "unsaved":
                // the text is not the file's either: what the user is told to do is to save it.
                Hold("Board.frm", form, saved: false, file: Windows1252.GetBytes(Board("target.Left = edge")));
                expected = FormPorter.Format("Unsaved", "Board.frm");
                break;
            case "read in another encoding":
                Hold("Board.frm", Encoding.UTF8.GetString(Windows1252.GetBytes(form)), file: Windows1252.GetBytes(form));
                expected = FormPortText.TextIsNotTheFiles("Board.frm", "windows-1252");
                break;
            case "a split module":
                Hold("Board.frm", form);
                Hold("Module1.bas", module, parsed: parse => parse with { First = parse });
                expected = RefactoringTitles.RenameRefusal(RenameRefusalKind.SplitBlock, "Module1");
                break;
            case "a module with a syntax error":
                Hold("Board.frm", form);
                Hold("Module1.bas", module + "Public Sub (\r\n");
                expected = FormPorter.Format("NotChecked", "Board.frm", "Module1");
                break;
            case "a module with no tree":
                Hold("Board.frm", form);
                Hold("Module1.bas", module, parsed: _ => new ModuleParseResult());
                expected = FormPorter.Format("NotChecked", "Board.frm", "Module1");
                break;
            case "a target that exists":
                Hold("Board.frm", form);
                _files.AddFile(Path.Combine(Root, "Board.xaml"), new MockFileData(string.Empty));
                expected = FormPorter.Format("TargetExists", "Board.xaml", "Board.frm");
                break;
            case "a control RDForms cannot show":
                Hold("Board.frm", string.Format(BoardWithAFrx, "   Begin MSChart20Lib.MSChart Chart1 \r\n      Height          =   1335\r\n   End\r\n"), companion: ItemsOf("Gulls", 1252));
                expected = FormPorter.Format("ControlsNotShown", "Board.frm", "Chart1 (MSChart20Lib.MSChart)");
                break;
            case "a class module":
                Hold("Widget.cls", Lines("VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", "Attribute VB_Name = \"Widget\""));
                asked = "Widget.cls";
                expected = FormPortText.NotAForm("Widget.cls");
                break;
            case "a file of no project":
                Hold("Module1.bas", module);
                expected = FormPortText.NotAForm("Board.frm");
                break;
            case "a file that is gone":
                Hold("Board.frm", form);
                _files.RemoveFile(Path.Combine(Root, "Board.frm"));
                break;
        }

        var refusal = await RefusalAsync(asked);

        if (expected is null)
        {
            // the file system's own words, which name the file.
            StringAssert.Contains(refusal, "Board.frm");
        }
        else
        {
            Assert.AreEqual(expected, refusal);
        }

        Assert.IsEmpty(_sent);
        Assert.IsEmpty(Told<ShowMessageParams>());
    }

    // the client's text has its own line endings, which move no line and no character.
    [TestMethod]
    public async Task AForm_WhoseTextHasOtherLineEndingsThanItsFile_IsPorted()
    {
        Hold("Board.frm", Board(), file: Windows1252.GetBytes(Board().Replace("\r\n", "\n")));

        _ = await PortAsync();

        Assert.HasCount(1, _sent);
    }

    [TestMethod]
    [DataRow("workspace/applyEdit")]
    [DataRow("didRename")]
    [DataRow("create")]
    [DataRow("delete")]
    public async Task AClientThatCannotMakeTheEdit_IsRefused_AndSentNothing(string without)
    {
        Hold("Board.frm", Board());
        _client.Capabilities.Returns(Client(
            applies: without != "workspace/applyEdit", tellsOfRenames: without != "didRename",
            but: without switch
            {
                "create" => [ResourceOperationKind.Create],
                "delete" => [ResourceOperationKind.Delete],
                _ => [],
            }));

        Assert.AreEqual(FormPortText.ClientCannot, await RefusalAsync());
        Assert.IsEmpty(_sent);
    }

    [TestMethod]
    [DataRow(null, DisplayName = "with no reason")]
    [DataRow("Module1.bas has changed.", DisplayName = "with its reason")]
    public async Task AnEditTheClientDidNotApply_IsARefusal_WithItsReason_AndNoPortIsAnnounced(string? reason)
    {
        Hold("Board.frm", Board());
        _answer = () => new ApplyWorkspaceEditResponse { Applied = false, FailureReason = reason };

        Assert.AreEqual(FormPortText.NotApplied("Board.frm", reason), await RefusalAsync());
        Assert.IsEmpty(Told<ShowMessageParams>());
        Assert.IsEmpty(Told<LogMessageParams>());
    }

    [TestMethod]
    public async Task AClientThatAnswersAnError_IsARefusal_WithTheError()
    {
        Hold("Board.frm", Board());
        _answer = () => throw new InvalidOperationException("The editor is closing.");

        Assert.AreEqual(FormPortText.NotApplied("Board.frm", "The editor is closing."), await RefusalAsync());
        Assert.IsEmpty(Told<ShowMessageParams>());
    }

    [TestMethod]
    [DataRow("en", 0, "Board.frm is ported to RDForms. Save any file that is still unsaved.")]
    [DataRow("en", 1, "Board.frm is ported to RDForms, with 1 warning: see the RDCore output. Save any file that is still unsaved.")]
    [DataRow("en", 2, "Board.frm is ported to RDForms, with 2 warnings: see the RDCore output. Save any file that is still unsaved.")]
    [DataRow("fr", 0, "Board.frm est porté vers RDForms. Enregistrez les fichiers qui ne le sont pas encore.")]
    [DataRow("fr", 1, "Board.frm est porté vers RDForms, avec 1 avertissement : voir la sortie RDCore. Enregistrez les fichiers qui ne le sont pas encore.")]
    [DataRow("fr", 2, "Board.frm est porté vers RDForms, avec 2 avertissements : voir la sortie RDCore. Enregistrez les fichiers qui ne le sont pas encore.")]
    public void TheMessage_HasTheNumberOfWarnings_InTheLanguageOfTheUser(string culture, int warnings, string message)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            Assert.AreEqual(message, FormPortText.Ported("Board.frm", warnings));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    // the server asks the client to apply the edit while the client waits for the command's answer.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task OverTheWire_TheClientAppliesTheEdit_WhileTheCommandRuns_ThenReadsItsAnswer()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        Hold("Board.frm", Board("target.Left = edge"));
        var toServer = new Pipe();
        var toClient = new Pipe();
        var applied = new ConcurrentQueue<ApplyWorkspaceEditParams>();
        var serving = OmniSharpLanguageServer.From(server => server
            .WithInput(toServer.Reader)
            .WithOutput(toClient.Writer)
            .WithServices(services => services.AddSingleton<IServerCommand>(provider => Sut(
                new ClientEdits(() => provider.GetService<ILanguageServerFacade>()), provider.GetRequiredService<ILanguageServerFacade>())))
            .WithHandler<ExecuteCommandHandler>(), timeout.Token);
        var connecting = LanguageClient.From(client => client
            .WithInput(toClient.Reader)
            .WithOutput(toServer.Writer)
            .WithClientCapabilities(Client())
            .OnApplyWorkspaceEdit(request =>
            {
                applied.Enqueue(request);
                return Task.FromResult(new ApplyWorkspaceEditResponse { Applied = true });
            }), timeout.Token);

        await Task.WhenAll(serving, connecting);
        using var server = await serving;
        using var languageClient = await connecting;

        var answer = await languageClient.SendRequest("workspace/executeCommand", new ExecuteCommandParams
        {
            Command = ServerCommands.PortForm, Arguments = Named("Board.frm"),
        }).Returning<JToken>(timeout.Token);

        var changes = applied.Single().Edit.DocumentChanges!.ToArray();
        Assert.AreEqual(1, changes[0].TextDocumentEdit!.TextDocument.Version, "the .frm's, whose edit is sent though it changes nothing");
        Assert.AreEqual("Board.rdform", FileOf(changes[1].RenameFile!.NewUri));
        Assert.IsTrue(answer["notices"]!.Any(notice => notice["code"]!.Value<string>()!.StartsWith("portForm.", StringComparison.Ordinal)));
    }
}
