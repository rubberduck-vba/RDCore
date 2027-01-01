using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.Forms.Design;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer.Designer;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using System.Text;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// What a form designer asks of the code of a form: the handlers of its events, a rename by name, and the files of a new form.
/// </summary>
[TestClass]
public sealed class DesignerCodeTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-designer-ws");
    private static readonly string OtherRoot = Path.Combine(Path.GetTempPath(), "rdcore-designer-other");

    private const string Header = "Attribute VB_Name = \"Board\"\r\nAttribute VB_PredeclaredId = True\r\nOption Explicit\r\n";

    private static readonly Lazy<ReferencedLibraries> RDForms = new(()
        => LibrarySymbolProvider.Load(ShippedLibrariesTests.Platform, [new RDCoreReference { Name = "RDForms" }], SupportedLanguages.VB6));

    // the symbols of the library under each project, made once for all the tests, as the server makes them once for all it is asked.
    private static readonly ConcurrentDictionary<Uri, Lazy<IReadOnlyList<Symbol>>> LibrarySymbols = new();

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IWorkspaceProjects _projects = Substitute.For<IWorkspaceProjects>();
    private readonly OpenFormDocuments _openForms = new(NullLogger<OpenFormDocuments>.Instance);
    private readonly MockFileSystem _files = new();
    private readonly ModuleLiveBranches _branches;
    private readonly ILanguageServer _server = Substitute.For<ILanguageServer>();
    private readonly DesignerCode _sut;

    public DesignerCodeTests()
    {
        FormDesigner.Register(FormXamlDocumentReader.Instance);
        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns([]);
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        _projects.Projects.Returns([
            new WorkspaceProject(Root, new ProjectFile(Root, new RDCoreProject { Name = "Game" })),
            new WorkspaceProject(OtherRoot, new ProjectFile(OtherRoot, new RDCoreProject { Name = "Shared" }))]);
        _projects.Folders.Returns(new WorkspaceFolders([Root, OtherRoot]));

        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => LibrarySymbols.GetOrAdd(call.Arg<Uri>(),
            root => new(() => [.. new LibrarySymbolProvider(root, RDForms.Value, true).ProvideSymbols()])).Value);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = SupportedLanguages.VB6.Id } });
        _branches = new ModuleLiveBranches(_documents, _parsing);
        var rename = new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options, _projects), libraries, options,
            NullLogger<RenameService>.Instance, _projects, liveBranches: _branches, openForms: _openForms);
        _sut = new DesignerCode(rename, _projects, _files, () => SupportedLanguages.VB6)
        {
            Server = _server,
            Client = new ClientCapabilities
            {
                Workspace = new WorkspaceClientCapabilities
                {
                    WorkspaceEdit = new WorkspaceEditCapability { DocumentChanges = true, ResourceOperations = new Container<ResourceOperationKind>(ResourceOperationKind.Rename) },
                    FileOperations = new FileOperationsWorkspaceClientCapabilities { DidRename = true },
                },
            },
        };
    }

    private static string Xaml(params string[] controls)
        => "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"2\" Name=\"Board\" Width=\"300\" Height=\"200\">\n"
            + string.Concat(controls.Select(control => $"  <{control} />\n")) + "</Form>\n";

    private static readonly string Plain = Xaml("TextBox Name=\"Text1\"", "CommandButton Name=\"Choice\" Index=\"0\"", "CommandButton Name=\"Choice\" Index=\"1\"");

    private static Uri At(string fileName, string? root = null) => DocumentUri.From(Path.Combine(root ?? Root, fileName)).ToUri();

    private static DesignerControlName Control(string name, int? index = null) => new() { Name = name, Index = index };

    // a module of the workspace, as the editor has it; an RDForms form's document is saved with a text.
    private SDK.Model.AST.ModuleParseResult Module(string fileName, string code, string? saved = null, int version = 1, string? root = null)
    {
        var module = new WorkspaceDocument(fileName, root ?? Root, code, version) { Companion = saved is null ? default : Encoding.UTF8.GetBytes(saved) };
        var uri = module.Id.Uri.ToUri();
        var parse = new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(module));
        if (saved is not null)
        {
            parse = parse with { Designer = FormXamlDocumentReader.DescriptorOf(saved) };
        }

        var all = _documents.GetAllDocuments().Where(document => document.Id != module.Id).Append(module).ToList();
        _documents.GetAllDocuments().Returns(all);
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = module; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
        _parsing.TryGetCached(uri, version, out Arg.Any<SDK.Model.AST.ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        return parse;
    }

    private Task<DesignerHandlerResult> HandlerAsync(DesignerControlName? control, string? raised, string? xaml = null)
        => _sut.HandlerAsync(new DesignerHandlerParams { Uri = At("Board.xaml"), Text = xaml ?? Plain, Control = control, Event = raised }, CancellationToken.None);

    private async Task<string[]> HandledAsync(DesignerControlName? control, string? xaml = null)
    {
        var answer = await _sut.EventsAsync(new DesignerEventsParams { Uri = At("Board.xaml"), Text = xaml ?? Plain, Control = control }, CancellationToken.None);
        Assert.IsNull(answer.Problem);
        return [.. answer.Events.Where(each => each.IsHandled).Select(each => each.Name)];
    }

    // the module once the handler's edit of it is made, with a | where the caret goes.
    private static string Written(string code, DesignerHandlerResult answer)
    {
        Assert.IsNull(answer.Problem);
        var (uri, edits) = answer.Edit!.Changes.Single();
        Assert.AreEqual(answer.Uri!.OriginalString, uri);
        return Caret(TextLines.Apply(code, edits).Text, answer.Position!.Value);
    }

    private static string Caret(string code, SourcePosition position) => code.Insert(TextLines.Of(code).Offset(position), "|");

    // ---- the handler ----

    [TestMethod]
    [DataRow("Private Sub Text1_KeyPress(KeyAscii As Integer)\r\n    |Beep\r\nEnd Sub\r\n", DisplayName = "the first line, after its indent")]
    [DataRow("Sub TEXT1_keypress(a%)\r\n|\r\nEnd Sub\r\n", DisplayName = "in another case, with another name for the parameter")]
    [DataRow("Private Sub Text1_KeyPress(KeyAscii As Integer)|\r\nEnd Sub\r\n", DisplayName = "no line in it")]
    [DataRow("Private Sub Text1_KeyPress( _\r\n  KeyAscii As Integer)\r\n\t|Beep\r\nEnd Sub\r\n", DisplayName = "a header of two lines")]
    [DataRow("Private Sub Text1_KeyPress(KeyAscii As Integer)\r\nAttribute Text1_KeyPress.VB_Description = \"x\"\r\n  |Beep\r\nEnd Sub\r\n", DisplayName = "an attribute")]
    [DataRow("Private Sub Text1_KeyPress(KeyAscii As Integer)|: Beep: End Sub\r\n", DisplayName = "one line")]
    public async Task AHandlerTheEventCalls_IsFound(string procedure)
    {
        var code = Header + procedure.Replace("|", string.Empty);
        Module("Board.rdform", code, Plain);

        var answer = await HandlerAsync(Control("Text1"), "keyPRESS");

        Assert.IsNull(answer.Problem);
        Assert.IsNull(answer.Edit);
        Assert.AreEqual(At("Board.rdform"), answer.Uri);
        Assert.AreEqual(Header + procedure, Caret(code, answer.Position!.Value));
        CollectionAssert.AreEqual(new[] { "KeyPress" }, await HandledAsync(Control("Text1")));
    }

    [TestMethod]
    [DataRow("Option Explicit\n", "Option Explicit\n\nPrivate Sub Text1_KeyPress(KeyAscii As Integer)\n    |\nEnd Sub\n", DisplayName = "no procedure, line feeds")]
    [DataRow("Option Explicit", "Option Explicit\r\n\r\nPrivate Sub Text1_KeyPress(KeyAscii As Integer)\r\n    |\r\nEnd Sub\r\n", DisplayName = "no line end")]
    [DataRow("Sub A()\r\nEnd Sub\r\n' last\r\n", "Sub A()\r\nEnd Sub\r\n\r\nPrivate Sub Text1_KeyPress(KeyAscii As Integer)\r\n    |\r\nEnd Sub\r\n' last\r\n", DisplayName = "after the last procedure")]
    [DataRow("#If True Then\r\nSub A()\r\nEnd Sub\r\n#End If\r\n\r\n",
        "#If True Then\r\nSub A()\r\nEnd Sub\r\n#End If\r\n\r\nPrivate Sub Text1_KeyPress(KeyAscii As Integer)\r\n    |\r\nEnd Sub\r\n\r\n", DisplayName = "the last procedure is in a #If block")]
    public async Task ANewHandler_IsWrittenAfterTheLastProcedure_WithTheLineEndsOfTheModule(string code, string expected)
    {
        Module("Board.rdform", code, Plain);

        Assert.AreEqual(expected, Written(code, await HandlerAsync(Control("Text1"), "KeyPress")));
    }

    [TestMethod]
    [DataRow(null, null, null, "Form_Load()", DisplayName = "the form's default event")]
    [DataRow(null, null, "Unload", "Form_Unload(Cancel As Integer)", DisplayName = "an event of the form")]
    [DataRow("Text1", null, null, "Text1_Changed()", DisplayName = "a control's default event")]
    [DataRow("Choice", 1, "Click", "Choice_Click(Index As Integer)", DisplayName = "a control array")]
    [DataRow("Tabs", 0, "DblClick", "Tabs_DblClick(Index As Integer, ItemIndex As Long, Cancel As Boolean)", DisplayName = "an array's event that has an Index")]
    public async Task ANewHandler_HasTheParametersOfTheEvent(string? control, int? index, string? raised, string expected)
    {
        var xaml = Xaml("TextBox Name=\"Text1\"", "CommandButton Name=\"Choice\" Index=\"1\"", "TabStrip Name=\"Tabs\" Index=\"0\"");
        Module("Board.rdform", Header, xaml);

        var written = Written(Header, await HandlerAsync(control is null ? null : Control(control, index), raised, xaml));

        StringAssert.Contains(written, $"\r\nPrivate Sub {expected}\r\n    |\r\nEnd Sub\r\n");
    }

    // a page is in a MultiPage only, whose events are about it: it has none of its own.
    public static IEnumerable<object?[]> Classes
        => FormDesign.Classes(CultureInfo.InvariantCulture).Where(each => each.ClassName != "Page")
            .SelectMany(each => new object?[][] { [each.ClassName, null], [each.ClassName, 0] })
            .Prepend([null, null]);

    // every class is about 400 ms a row on a busy machine; one, whose events have an Index of their own, is checked with the fast tests.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DynamicData(nameof(Classes))]
    public Task EachHandlerThatIsWritten_IsTheOneItsEventCalls(string? className, int? index) => AssertEachIsCalledAsync(className, index);

    [TestMethod]
    public Task EachHandlerOfAControlArray_IsTheOneItsEventCalls() => AssertEachIsCalledAsync("TabStrip", 0);

    // a module with the handlers of all of a class's events, as each is written: each is then the one its event calls.
    private async Task AssertEachIsCalledAsync(string? className, int? index)
    {
        // the format 2026.1: a form of an earlier one has no panel.
        var xaml = (className is null ? Xaml() : Xaml($"{className} Name=\"It\"{(index is null ? string.Empty : $" Index=\"{index}\"")}"))
            .Replace($"{FormXaml.Namespace}\" FormatVersion=\"2\"", $"{FormXaml.Namespace2026_1}\"", StringComparison.Ordinal);
        var control = className is null ? null : Control("It", index);
        Module("Board.rdform", Header, xaml);
        // as an editor has it: the workspace is composed once for each text of the module.
        _openForms.Opened(DocumentUri.From(At("Board.xaml")), xaml, 1);
        var events = FormDesign.EventsOf(xaml, control is null ? null : new DesignControl("It", index), CultureInfo.InvariantCulture)!;
        var code = Header;
        foreach (var raised in events)
        {
            code += Written(Header, await HandlerAsync(control, raised.Name, xaml))[Header.Length..].Replace("|", string.Empty);
        }

        Module("Board.rdform", code, xaml, version: 2);
        foreach (var raised in events)
        {
            var found = await HandlerAsync(control, raised.Name, xaml);

            Assert.IsNull(found.Problem, $"{raised.Name}: {found.Problem}");
            Assert.IsNull(found.Edit, raised.Name);
        }

        CollectionAssert.AreEqual(events.Select(each => each.Name).ToArray(), await HandledAsync(control, xaml));
    }

    // the client compares it with the version it has, before it applies the edit or puts the caret there.
    [TestMethod]
    [DataRow("KeyPress", true, 5, DisplayName = "a new handler")]
    [DataRow("Changed", true, 5, DisplayName = "one that is there")]
    [DataRow("KeyPress", false, null, DisplayName = "a new handler, in a module that is not open")]
    [DataRow("Nope", true, null, DisplayName = "no answer")]
    public async Task TheAnswer_SaysTheVersionOfTheModule(string raised, bool isOpen, int? expected)
    {
        Module("Board.rdform", BoardCode, Plain, version: 5);
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(isOpen);

        Assert.AreEqual(expected, (await HandlerAsync(Control("Text1"), raised)).Version);
    }

    [TestMethod]
    [DataRow("Private Sub Text1_KeyPress(ByVal KeyAscii As Long)\r\nEnd Sub\r\n", nameof(DesignerMessages.HandlerNotCalled), DisplayName = "another signature")]
    [DataRow("Private Function Text1_KeyPress(KeyAscii As Integer)\r\nEnd Function\r\n", nameof(DesignerMessages.HandlerNotCalled), DisplayName = "a function")]
    [DataRow("Private Sub Other()\r\n    x = (\r\nEnd Sub\r\n", nameof(DesignerMessages.CodeNotReadAt), DisplayName = "a syntax error")]
    public async Task AProcedureThatWouldNotCompile_IsNotWritten(string code, string problem)
    {
        Module("Board.rdform", Header + code, Plain);

        var answer = await HandlerAsync(Control("Text1"), "KeyPress");

        Assert.IsNull(answer.Edit);
        Assert.IsNull(answer.Uri);
        AssertSays(problem, answer.Problem);
        Assert.IsEmpty(await HandledAsync(Control("Text1")));
    }

    // a message, up to the first thing it says of its own.
    private static void AssertSays(string message, string? problem)
        => StringAssert.StartsWith(problem, DesignerMessages.ResourceManager.GetString(message)!.Split('{')[0]);

    [TestMethod]
    public async Task AHandlerWhereTheCodeHasASyntaxErrorElsewhere_IsFound()
    {
        Module("Board.rdform", Header + "Private Sub Text1_Changed()\r\n    Beep\r\nEnd Sub\r\nPrivate Sub Other()\r\n    x = (\r\nEnd Sub\r\n", Plain);

        Assert.AreEqual(new SourcePosition(4, 4), (await HandlerAsync(Control("Text1"), "Changed")).Position);
    }

    // MS-VBAL §3.4: a procedure of a branch that is not live is none of the program's.
    [TestMethod]
    [DataRow(0, DisplayName = "the first branch is dead")]
    [DataRow(1, DisplayName = "the second is")]
    public async Task AHandlerInABranch_IsFoundWhenTheBranchIsLive(int dead)
    {
        var parse = Module("Board.rdform", Header + "#If Win64 Then\r\nSub Text1_Changed()\r\n Beep\r\nEnd Sub\r\n#End If\r\n#If Win32 Then\r\nSub Text1_KeyPress(a%)\r\n Beep\r\nEnd Sub\r\n#End If\r\n", Plain);
        _branches.Record(parse, [parse.PrecompilerTrivia.SelectMany(node => node.Descendants().Prepend(node)).OfType<PrecompilerIfBlockStatementNode>().ElementAt(dead)
            .Children.OfType<PrecompilerTriviaNode>().First().SourceLocation]);
        string[] names = ["Changed", "KeyPress"];

        var live = await HandlerAsync(Control("Text1"), names[1 - dead]);
        var notCompiled = await HandlerAsync(Control("Text1"), names[dead]);

        Assert.AreEqual(new SourcePosition(dead == 0 ? 10 : 5, 1), live.Position);
        Assert.IsNull(live.Edit);
        Assert.AreEqual(string.Format(CultureInfo.InvariantCulture, DesignerMessages.HandlerNotCompiled, $"Text1_{names[dead]}"), notCompiled.Problem);
        CollectionAssert.AreEqual(new[] { names[1 - dead] }, await HandledAsync(Control("Text1")));
    }

    [TestMethod]
    [DataRow("Text1", "Nope", nameof(DesignerMessages.NoEvent), DisplayName = "an event the class does not have")]
    [DataRow("Text9", "Changed", nameof(DesignerMessages.NoProperties), DisplayName = "a control the form does not have")]
    public async Task WhatTheFormDoesNotHave_IsRefused(string control, string raised, string problem)
    {
        Module("Board.rdform", Header, Plain);

        Assert.AreEqual(string.Format(CultureInfo.InvariantCulture, DesignerMessages.ResourceManager.GetString(problem)!, control, raised),
            (await HandlerAsync(Control(control), raised)).Problem);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "no project has the module")]
    [DataRow(true, DisplayName = "the module has no tree")]
    public async Task TheEventsOfAForm_WhoseCodeIsNotKnown_SayWhy_AndNotThatNoneIsHandled(bool isListed)
    {
        if (isListed)
        {
            var parse = Module("Board.rdform", BoardCode, Plain) with { SyntaxTree = null };
            _parsing.ParseDocumentAsync(At("Board.rdform"), Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
        }

        var answer = await _sut.EventsAsync(new DesignerEventsParams { Uri = At("Board.xaml"), Text = Plain, Control = Control("Text1") }, CancellationToken.None);

        Assert.IsEmpty(answer.Events);
        Assert.AreEqual(isListed ? string.Format(CultureInfo.InvariantCulture, DesignerMessages.CodeNotRead, "Board.rdform") : DesignerMessages.NoModule, answer.Problem);
        Assert.AreEqual(answer.Problem, (await HandlerAsync(Control("Text1"), "Changed")).Problem);
    }

    // the runtime calls the one procedure for both.
    [TestMethod]
    public async Task AControlNamedForm_SharesTheHandlersOfTheForm()
    {
        var xaml = Xaml("PictureBox Name=\"Form\"");
        Module("Board.rdform", Header + "Sub Form_Click()\r\nEnd Sub\r\n", xaml);

        CollectionAssert.AreEqual(new[] { "Click" }, await HandledAsync(Control("Form"), xaml));
        CollectionAssert.AreEqual(new[] { "Click" }, await HandledAsync(null, xaml));
    }

    // a control the user has just added, or renamed, is in the text the client sends and not in the file.
    [TestMethod]
    public async Task AControlOfTheTextThatIsSent_HasItsHandlers()
    {
        Module("Board.rdform", Header + "Sub New1_Changed()\r\nEnd Sub\r\n", Plain);

        CollectionAssert.AreEqual(new[] { "Changed" }, await HandledAsync(Control("New1"), Xaml("TextBox Name=\"New1\"")));
    }

    // ---- the rename ----

    private const string BoardCode = Header + "Private Sub Text1_Changed()\r\n    Choice(0).Caption = Text1.Text\r\nEnd Sub\r\nPrivate Sub Choice_Click(Index As Integer)\r\nEnd Sub\r\n";

    private Task<DesignerRenameResult> RenameAsync(DesignerControlName? control, string newName, string? xaml = null)
        => _sut.RenameAsync(new DesignerRenameParams { Uri = At("Board.xaml"), Text = xaml ?? Plain, Control = control, NewName = newName }, CancellationToken.None);

    private static (string Text, int? Version) Edited(DesignerRenameResult answer, string fileName, string text)
    {
        Assert.IsNull(answer.Problem);
        var change = answer.Edit!.DocumentChanges.Single(each => each.TextDocument is { } document && DocumentUri.From(document.Uri!) == DocumentUri.From(At(fileName)));
        return (TextLines.Apply(text, change.Edits).Text, change.TextDocument!.Version);
    }

    [TestMethod]
    [DataRow("Text1", null, "Title", DisplayName = "a control")]
    [DataRow("Choice", 1, "Answer", DisplayName = "a control array")]
    public async Task ARename_IsOfTheHandlersTheCodeAndTheDocument(string name, int? index, string newName)
    {
        Module("Board.rdform", BoardCode, Plain, version: 3);
        _openForms.Opened(DocumentUri.From(At("Board.xaml")), Plain, 7);

        var answer = await RenameAsync(Control(name, index), newName);

        Assert.AreEqual((Plain.Replace($"\"{name}\"", $"\"{newName}\""), (int?)7), Edited(answer, "Board.xaml", Plain));
        Assert.AreEqual((BoardCode.Replace(name, newName), (int?)3), Edited(answer, "Board.rdform", BoardCode));
        Assert.AreEqual(Control(newName, index), answer.Select);
    }

    // the edits are of the text that is sent: no version of the document says which one that is.
    [TestMethod]
    public async Task ARenameWithANewerText_EditsThatText()
    {
        Module("Board.rdform", BoardCode, Plain);
        _openForms.Opened(DocumentUri.From(At("Board.xaml")), Plain, 7);
        var newer = "<!-- newer -->\n" + Xaml("TextBox Name=\"Text1\"", "TextBox Name=\"Text2\"");

        Assert.AreEqual((newer.Replace("Text2", "Note"), (int?)null), Edited(await RenameAsync(Control("Text2"), "Note", newer), "Board.xaml", newer));
        Assert.AreEqual(newer.Replace("Text1", "Title"), Edited(await RenameAsync(Control("Text1"), "Title", newer), "Board.xaml", newer).Text);
    }

    [TestMethod]
    [DataRow("Choice", DisplayName = "another control's name")]
    [DataRow("2nd", DisplayName = "not a name")]
    [DataRow("", DisplayName = "nothing")]
    public async Task ARefusedRename_SaysWhy(string newName)
    {
        Module("Board.rdform", BoardCode, Plain);

        var answer = await RenameAsync(Control("Text1"), newName);

        Assert.IsFalse(string.IsNullOrEmpty(answer.Problem));
        Assert.IsNull(answer.Edit);
        Assert.IsNull(answer.Select);
    }

    // a use that only its name tells: the user is asked about the strings, then about the late-bound accesses, as for a rename from the code.
    private const string ByName = "Private Sub Mark(ByVal it As Object)\r\n    CallByName it, \"Text1\", VbGet\r\nEnd Sub\r\n";
    private const string LateBound = "Private Sub Show()\r\n    Dim o As Object\r\n    Set o = Board\r\n    o.Text1.Text = \"a\"\r\nEnd Sub\r\n";

    private static readonly string Renamed = BoardCode.Replace("Text1", "Title");

    [TestMethod]
    [DataRow(true, true, DisplayName = "both are renamed")]
    [DataRow(true, false, DisplayName = "the string only")]
    [DataRow(false, true, DisplayName = "the late-bound access only")]
    [DataRow(false, false, DisplayName = "neither")]
    public async Task AUseFoundByItsNameAlone_IsRenamedWhenTheUserSaysSo(bool inString, bool lateBound)
    {
        Module("Board.rdform", BoardCode + ByName + LateBound, Plain);
        var asked = Answers((question, number) => question.Actions!.ElementAt((number == 1 ? inString : lateBound) ? 0 : 1));

        var answer = await RenameAsync(Control("Text1"), "Title");

        Assert.AreEqual(Renamed + (inString ? ByName.Replace("Text1", "Title") : ByName) + (lateBound ? LateBound.Replace("Text1", "Title") : LateBound),
            Edited(answer, "Board.rdform", BoardCode + ByName + LateBound).Text);
        Assert.HasCount(2, asked);
        _server.Window.DidNotReceiveWithAnyArgs().SendNotification(default(ShowMessageParams)!);
    }

    [TestMethod]
    public async Task ARenameWhoseUserDoesNotChoose_ChangesNothing()
    {
        Module("Board.rdform", BoardCode + ByName, Plain);
        var asked = Answers((_, _) => null);

        Assert.AreEqual(new DesignerRenameResult(), await RenameAsync(Control("Text1"), "Title"));
        Assert.HasCount(1, asked);
    }

    [TestMethod]
    public async Task AClientThatCannotAsk_IsToldWhyNothingIsRenamed()
    {
        Module("Board.rdform", BoardCode + ByName, Plain);
        _server.Window.SendRequest(Arg.Any<ShowMessageRequestParams>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new MethodNotSupportedException("1", "window/showMessageRequest"));

        var answer = await RenameAsync(Control("Text1"), "Title");

        Assert.IsNull(answer.Edit);
        AssertSays(nameof(DesignerMessages.ClientCannotAsk), answer.Problem);
    }

    [TestMethod]
    public async Task AClientWithNoUserToAsk_IsToldThatTheUsesAreLeft()
    {
        Module("Board.rdform", BoardCode + ByName, Plain);
        var expected = Substitute.For<IPlatformClientCapabilitiesService>();
        expected.Expects(Arg.Any<Func<LanguageServerCapabilities, CorePlatformClientCapability>>()).Returns(true);
        _server.Services.GetService(typeof(IPlatformClientCapabilitiesService)).Returns(expected);
        var asked = Answers((_, _) => null);

        Assert.AreEqual(Renamed + ByName, Edited(await RenameAsync(Control("Text1"), "Title"), "Board.rdform", BoardCode + ByName).Text);

        Assert.IsEmpty(asked);
        _server.Window.Received(1).SendNotification(Arg.Is<ShowMessageParams>(sent => sent.Message == string.Format(CultureInfo.InvariantCulture, DesignerMessages.UsesLeft, "Text1")));
    }

    // what the user is asked, each question and its number answered as it is said here.
    private List<ShowMessageRequestParams> Answers(Func<ShowMessageRequestParams, int, MessageActionItem?> answer)
    {
        List<ShowMessageRequestParams> asked = [];
        _server.Window.SendRequest(Arg.Any<ShowMessageRequestParams>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            asked.Add(call.Arg<ShowMessageRequestParams>());
            return Task.FromResult(answer(asked[^1], asked.Count)!);
        });
        return asked;
    }

    [TestMethod]
    public async Task TheFormsRename_RenamesEachOfItsFiles_ThenEditsIt()
    {
        Module("Board.rdform", BoardCode, Plain);

        var answer = await RenameAsync(null, "Panel");

        Assert.IsNull(answer.Problem);
        Assert.IsNull(answer.Select);
        var changes = answer.Edit!.DocumentChanges;
        CollectionAssert.AreEqual(new[] { ("rename", "Board.rdform", "Panel.rdform"), ("rename", "Board.xaml", "Panel.xaml") },
            changes.Where(change => change.Kind is not null).Select(change => (change.Kind, Path.GetFileName(change.OldUri!.LocalPath), Path.GetFileName(change.NewUri!.LocalPath))).ToArray());
        // the open module's version is checked before its file is renamed, by no edits of it, and each text is edited where its file is by then.
        CollectionAssert.AreEqual(new[] { "Board.rdform 0", "rename Panel.rdform 0", "rename Panel.xaml 0", "Panel.rdform", "Panel.xaml" },
            changes.Select((change, at) => $"{change.Kind} {Path.GetFileName((change.NewUri ?? change.TextDocument!.Uri)!.LocalPath)}{(at < 3 ? $" {change.Edits.Count}" : string.Empty)}".TrimStart()).ToArray());
        Assert.AreEqual(1, changes[0].TextDocument!.Version);
        Assert.AreEqual(BoardCode.Replace("Board", "Panel"), Edited(answer, "Panel.rdform", BoardCode).Text);
        Assert.AreEqual(Plain.Replace("Board", "Panel"), Edited(answer, "Panel.xaml", Plain).Text);
    }

    [TestMethod]
    public async Task TheFormsRename_IsRefusedForAClientThatRenamesNoFile_AndAControlsIsNot()
    {
        Module("Board.rdform", BoardCode, Plain);
        _sut.Client = new ClientCapabilities();

        Assert.AreEqual(DesignerMessages.ClientCannotRename, (await RenameAsync(null, "Panel")).Problem);
        Assert.IsNull((await RenameAsync(Control("Text1"), "Title")).Problem);
    }

    // ---- a form that no project has ----

    [TestMethod]
    [DataRow("Board.rdform", "Board.xaml", true, DisplayName = "no project has it")]
    [DataRow("Board.rdform", "board.XAML", true, DisplayName = "in another case")]
    [DataRow("Listed.rdform", "Listed.xaml", false, DisplayName = "the project has it")]
    [DataRow("Shared.rdform", "Shared.xaml", false, DisplayName = "another project has it")]
    [DataRow("Other.txt", "Other.xaml", false, DisplayName = "no form is beside it")]
    [DataRow(".git/Board.rdform", ".git/Board.xaml", false, DisplayName = "a folder that is left out")]
    [DataRow("../elsewhere/Board.rdform", "../elsewhere/Board.xaml", false, DisplayName = "no project is around it")]
    public void AForm_IsOutsideTheProjects_WhereOneCouldHaveIt(string module, string document, bool expected)
    {
        _files.AddFile(Path.GetFullPath(Path.Combine(Root, module)), new MockFileData(string.Empty));
        _files.AddFile(Path.GetFullPath(Path.Combine(Root, document)), new MockFileData(string.Empty));
        if (document == "board.XAML")
        {
            _files.AddFile(Path.Combine(Root, "board.rdform"), new MockFileData(string.Empty));
        }

        _projects.Projects.Returns([
            new WorkspaceProject(Root, new ProjectFile(Root, new RDCoreProject { Name = "Game", Modules = [new RDCoreModule { RelativeUri = "listed.rdform" }] })),
            new WorkspaceProject(OtherRoot, new ProjectFile(OtherRoot, new RDCoreProject { Name = "Shared", Modules = [new RDCoreModule { RelativeUri = "../rdcore-designer-ws/Shared.rdform" }] }))]);

        Assert.AreEqual(expected, _sut.IsOutsideProject(new Uri(Path.GetFullPath(Path.Combine(Root, document)))));
    }

    // ---- the folder a form's pictures are in ----

    private const string LogoForm = """<Form xmlns="https://rubberduckvba.ca/schemas/2026.1/rdforms" Name="Board" Width="100" Height="100"><Image Name="imgLogo" Picture="logo.png" /></Form>""";

    // the client's folders, each with the modules its project file lists; null for a folder that has none. What a run reads is asked of a run.
    [TestMethod]
    [DataRow("src/Board.xaml", "", "src/Board.rdform", null, "", DisplayName = "a form in a sub-folder")]
    [DataRow("inner/Board.xaml", "inner", "Other.rdform", "Board.rdform", "inner", DisplayName = "a project within a project")]
    [DataRow("inner/Board.xaml", "inner", "inner/Board.rdform", "Other.rdform", "", DisplayName = "the form of the outer project, in the folder of the inner one")]
    [DataRow("src/New.xaml", "", "Board.rdform", null, "", DisplayName = "a form that no project has yet")]
    [DataRow("src/Board.xaml", "", null, null, "", DisplayName = "a bare folder, with no project file")]
    [DataRow("../elsewhere/Board.xaml", "", "Board.rdform", null, null, DisplayName = "a document of no project")]
    public void TheProjectsFolder_OfAForm_IsTheOneItRunsWith(string document, string second, string? listed, string? listedBySecond, string? expected)
    {
        static RDCoreProject Of(string? module) => new() { Name = "Game", Modules = module is null ? [] : [new RDCoreModule { RelativeUri = module }] };

        var file = Path.GetFullPath(Path.Combine(Root, document));
        _files.AddFile(file, new MockFileData(LogoForm));
        _files.AddFile(Path.ChangeExtension(file, ".rdform"), new MockFileData(string.Empty));
        var primary = Substitute.For<IProjectFileService>();
        primary.Project.Returns(new ProjectFile(Root, listed is null ? Of(document.Replace(".xaml", ".rdform", StringComparison.Ordinal)) : Of(listed)) { IsSynthesized = listed is null });
        var projects = new WorkspaceProjects(primary, _files);
        projects.Initialize(Root, [Path.Combine(Root, second)], listed is null ? [] : [Root]);
        if (listedBySecond is not null)
        {
            projects.Add(new WorkspaceProject(Path.Combine(Root, second), new ProjectFile(Path.Combine(Root, second), Of(listedBySecond))));
        }

        var folder = new DesignerCode(null!, projects, _files, () => SupportedLanguages.VB6).ProjectFolderOf(DocumentUri.From(file).ToUri());

        Assert.AreEqual(expected is null ? null : WorkspacePaths.Normalized(Path.Combine(Root, expected)), folder is null ? null : WorkspacePaths.Normalized(folder));
        if (folder is not null)
        {
            _files.AddFile(Path.Combine(folder, "logo.png"), new MockFileData(Runtime.Pictures.TestPictureFiles.Png(4, 4)));
            var form = FormDesigner.Read("Board.rdform", BoardCode, Encoding.UTF8.GetBytes(LogoForm), out _)!;
            Assert.HasCount(1, RDCore.Runtime.Support.Host.ProgramPictures.OfProject(_files, NullLogger.Instance, SDK.Model.Symbols.SymbolUri.Module(folder, "Board"), form), "what a run reads");
        }
    }

    [TestMethod]
    public void ADocumentThatIsNoFile_HasNoProjectFolder()
        => Assert.IsNull(_sut.ProjectFolderOf(new Uri("untitled:Board.xaml")));

    // ---- a picture by the path of its file ----

    private static readonly string Pictured = LogoForm.Replace("<Image ", "<Image MouseIcon=\"assets/hand.cur\" ", StringComparison.Ordinal);

    private DesignerProperty PictureOf(string name, int version, Uri? document = null)
        => DesignerRequests.PropertiesOf(new DesignerPropertiesParams { Text = Pictured, Controls = [Control("imgLogo")], DesignerVersion = version },
            _sut.PictureFilesOf(document ?? At("Board.xaml"))).Properties.Single(each => each.Name == name);

    [TestMethod]
    public void APicture_IsAPath_AndSaysWhereTheProjectsFilesAre()
    {
        var (picture, pointer) = (PictureOf("Picture", DesignerServerCapability.Layout), PictureOf("MouseIcon", DesignerServerCapability.Layout));

        Assert.AreEqual((DesignerEditor.Picture, "logo.png", false), (picture.Editor, picture.Value, picture.IsReadOnly));
        Assert.AreEqual((At("logo.png"), At("assets/logo.png")), (new Uri(picture.PictureFiles!.ProjectFolder!, "logo.png"), new Uri(picture.PictureFiles.CopyFolder!, "logo.png")));
        CollectionAssert.Contains(picture.PictureFiles.Extensions.ToArray(), "png");
        CollectionAssert.AreEquivalent(new[] { "ico", "cur" }, pointer.PictureFiles!.Extensions.ToArray());
    }

    // what a client makes of the address is the folder's path.
    [TestMethod]
    public void AProjectsFolder_WithAnEscapeInItsName_KeepsItsName()
    {
        var folder = Path.Combine(Root, "a%20b");
        _projects.Projects.Returns([new WorkspaceProject(folder, new ProjectFile(folder, new RDCoreProject { Name = "Game" }))]);

        var files = _sut.PictureFilesOf(new Uri(Path.Combine(folder, "Board.xaml")))!;

        Assert.AreEqual(Path.Combine(folder, "logo.png"), new Uri(files.ProjectFolder!, "logo.png").LocalPath);
        Assert.AreEqual(Path.Combine(folder, "assets", "logo.png"), new Uri(files.CopyFolder!, "logo.png").LocalPath);
    }

    [TestMethod]
    public void APicture_IsTypedInAnOlderView_AndHasNoFilesToChooseWithoutAProject()
    {
        var old = PictureOf("Picture", DesignerServerCapability.Code);
        Assert.AreEqual((DesignerEditor.Text, "logo.png", false, null), (old.Editor, old.Value, old.IsReadOnly, old.PictureFiles));

        var outside = PictureOf("Picture", DesignerServerCapability.Layout, new Uri("untitled:Board.xaml"));
        Assert.AreEqual((DesignerEditor.Picture, null), (outside.Editor, outside.PictureFiles));
    }

    [TestMethod]
    public void AnAssetsFolderThatIsALink_IsNotCopiedTo()
    {
        var elsewhere = Path.GetFullPath(Path.Combine(Root, "../elsewhere"));
        _files.AddDirectory(elsewhere);
        _files.AddDirectory(Root);
        _files.Directory.CreateSymbolicLink(Path.Combine(Root, "assets"), elsewhere);

        var files = _sut.PictureFilesOf(At("Board.xaml"))!;

        Assert.AreEqual(files.ProjectFolder, files.CopyFolder);
    }

    private async Task<DesignerEditResult> SetPictureAsync(string? path, string property = "picture")
    {
        _files.AddFile(Path.Combine(Root, "assets", "new.png"), new MockFileData(string.Empty));
        _files.AddFile(Path.GetFullPath(Path.Combine(Root, "../outside.png")), new MockFileData(string.Empty));
        return await new DesignerRequests(null!, _sut, null!, NullLogger<DesignerRequests>.Instance).EditAsync(new DesignerEditParams
        {
            Uri = At("Board.xaml"), Text = LogoForm,
            Action = new DesignerAction { Kind = DesignerActionKind.Set, Controls = [Control("imgLogo")], Property = property, Value = path },
        }, CancellationToken.None);
    }

    [TestMethod]
    [DataRow("assets/new.png", " Picture=\"assets/new.png\"", DisplayName = "a file of the project")]
    [DataRow("ASSETS\\New.png", " Picture=\"ASSETS/New.png\"", DisplayName = "in another case, with a backslash")]
    [DataRow("logo.png", " Picture=\"logo.png\"", DisplayName = "the one it has, which is not there")]
    [DataRow("", "", DisplayName = "none")]
    public async Task APictureSet_IsWrittenAsItsPath(string path, string attribute)
    {
        var edited = await SetPictureAsync(path);

        Assert.IsNull(edited.Problem);
        Assert.AreEqual(LogoForm.Replace(" Picture=\"logo.png\"", attribute, StringComparison.Ordinal), RefactorTextEdit.Apply(LogoForm, edited.Edits));
    }

    [TestMethod]
    [DataRow("assets/none.png", DisplayName = "no such file")]
    [DataRow("../outside.png", DisplayName = "above the project")]
    [DataRow("assets/../../outside.png", DisplayName = "above it, through a folder")]
    [DataRow("C:/outside.png", DisplayName = "a drive")]
    [DataRow("//host/share/new.png", DisplayName = "another machine")]
    [DataRow("https://example.org/new.png", DisplayName = "a web address")]
    [DataRow("NUL.png", DisplayName = "a device")]
    public async Task APathThatNamesNoFileOfTheProject_IsRefused(string path)
    {
        var edited = await SetPictureAsync(path);

        Assert.IsEmpty(edited.Edits);
        StringAssert.Contains(edited.Problem, path);
    }

    [TestMethod]
    public async Task ATextWithAPoint_IsNoPathForAnotherProperty()
        => Assert.IsNull((await SetPictureAsync("assets/none.png", "Tag")).Problem);

    // ---- a new form ----

    private Task<DesignerNewFormResult> NewFormAsync(string? name, string? folder = null)
        => _sut.NewFormAsync(new DesignerNewFormParams { Folder = new Uri(folder ?? Root), Name = name }, CancellationToken.None);

    [TestMethod]
    public async Task TheNameProposed_IsTheFirstThatIsFree()
    {
        Module("Any.bas", "Attribute VB_Name = \"form1\"\r\n");
        _files.AddFile(Path.Combine(Root, "Form2.xaml"), new MockFileData(string.Empty));
        _files.AddFile(Path.Combine(Root, "Form3.rdform"), new MockFileData(string.Empty));

        var answer = await NewFormAsync(null);

        Assert.AreEqual("Form4", answer.Name);
        Assert.IsNull(answer.Problem);
        Assert.IsEmpty(answer.Files);
        Assert.AreEqual("Form1", (await NewFormAsync(null, OtherRoot)).Name, "the names of one project are not taken in another");
    }

    [TestMethod]
    [DataRow("", DisplayName = "the folder")]
    [DataRow("/", DisplayName = "with a slash")]
    public async Task ANewForm_IsAModuleAndAnEmptyForm(string end)
    {
        var folder = Path.Combine(Root, "My forms");
        var answer = await _sut.NewFormAsync(new DesignerNewFormParams { Folder = new Uri(new Uri(folder).AbsoluteUri + end), Name = "Menu" }, CancellationToken.None);

        Assert.IsNull(answer.Problem);
        var (module, document) = (answer.Files[0], answer.Files[1]);
        CollectionAssert.AreEqual(new[] { Path.Combine(folder, "Menu.rdform"), Path.Combine(folder, "Menu.xaml") }, answer.Files.Select(file => file.Uri!.LocalPath).ToArray());
        Assert.AreEqual(document.Uri, answer.Open);
        Assert.AreEqual("Attribute VB_Name = \"Menu\"\r\nAttribute VB_GlobalNameSpace = False\r\nAttribute VB_Creatable = False\r\n"
            + "Attribute VB_PredeclaredId = True\r\nAttribute VB_Exposed = False\r\nOption Explicit\r\n", module.Text);
        Assert.AreEqual(FormDesign.EmptyForm("Menu").TrimEnd() + "\n", document.Text);
        Assert.IsEmpty(_files.AllFiles, "the client writes the files");
    }

    // a client on Windows may write the folder as a path.
    [TestMethod]
    [DataRow("C:\\game\\", DisplayName = "a path")]
    [DataRow("file:///C:/game\\", DisplayName = "an address")]
    public void AFoldersAddress_ThatEndsWithABackslash_IsTheFolder(string folder)
        => Assert.AreEqual("file:///C:/game/Menu.rdform", DesignerCode.FileIn(new Uri(folder), "Menu.rdform").AbsoluteUri);

    [TestMethod]
    [DataRow("Any", DisplayName = "a module's name")]
    [DataRow("game", DisplayName = "the project's name")]
    [DataRow("Level", DisplayName = "a public Enum's name")]
    [DataRow("Taken", DisplayName = "a file's name")]
    [DataRow("a b", DisplayName = "not a name")]
    [DataRow("Sub", DisplayName = "a keyword")]
    [DataRow("A2345678901234567890123456789012", DisplayName = "a name of 32 characters")]
    public async Task ANameThatCannotBeTheForms_IsRefused(string name)
    {
        Module("Any.bas", "Attribute VB_Name = \"Any\"\r\nPublic Enum Level\r\n    Low\r\nEnd Enum\r\n");
        _files.AddFile(Path.Combine(Root, "Taken.xaml"), new MockFileData(string.Empty));

        var answer = await NewFormAsync(name);

        Assert.IsFalse(string.IsNullOrEmpty(answer.Problem));
        Assert.IsEmpty(answer.Files);
        Assert.IsNull(answer.Open);
    }

    [TestMethod]
    [DataRow("..", DisplayName = "outside the projects")]
    [DataRow(".git", DisplayName = "a folder whose name starts with a dot")]
    public async Task AFolderNoProjectHas_IsRefused(string folder)
        => Assert.AreEqual(DesignerMessages.NoProjectFolder, (await NewFormAsync("Menu", Path.GetFullPath(Path.Combine(Root, folder)))).Problem);
}
