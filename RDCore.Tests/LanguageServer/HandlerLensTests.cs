using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Serialization;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using System.Collections.Concurrent;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The code lens above a procedure an event calls (MS-VBAL §5.3.1.8): the class and the event, answered with its command.
/// </summary>
[TestClass]
public sealed class HandlerLensTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-handlerlens-ws");

    // the symbols of the libraries a test references, made once for all the tests, as the server makes them once for all it is asked.
    private static readonly ConcurrentDictionary<(Uri Root, string Language, string References), Lazy<IReadOnlyList<Symbol>>> LibrarySymbols = new();

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly ModuleLiveBranches _branches;
    private RenameService? _workspace;
    private string[] _references = [];

    public HandlerLensTests()
    {
        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns([]);
        _branches = new ModuleLiveBranches(_documents, _parsing);
    }

    private RenameService Workspace(SupportedLanguage language)
    {
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => LibrarySymbols.GetOrAdd((call.Arg<Uri>(), language.Id, string.Join(',', _references)),
            key => new(() => [.. new LibrarySymbolProvider(key.Root, LibrarySymbolProvider.Load(ShippedLibrariesTests.Platform,
                [.. _references.Select(name => new RDCoreReference { Name = name })], language), true).ProvideSymbols()])).Value);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = language.Id } });
        return _workspace ??= new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options), libraries, options,
            NullLogger<RenameService>.Instance, OneProject.Registry(), liveBranches: _branches);
    }

    private FormDescriptor? _designer;

    private ModuleParseResult Module(string fileName, params string[] lines)
    {
        var code = string.Join("\r\n", lines) + "\r\n";
        var module = new WorkspaceDocument(fileName, Root, code, version: 1);
        var uri = module.Id.Uri.ToUri();
        var parse = new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(module));
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        if (fileName.EndsWith(".frm", StringComparison.Ordinal))
        {
            parse = parse with { Designer = _designer ?? FormDesigner.Read(code) };
        }

        var all = _documents.GetAllDocuments().Append(module).ToList();
        _documents.GetAllDocuments().Returns(all);
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = module; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
        _parsing.TryGetCached(uri, 1, out Arg.Any<ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        return parse;
    }

    private void Class(string name, params string[] lines)
        => Module($"{name}.cls", ["VERSION 1.0 CLASS", "BEGIN", "  MultiUse = -1  'True", "END", $"Attribute VB_Name = \"{name}\"", .. lines]);

    private ModuleParseResult Form(params string[] code) => Module("Board.frm", [
        "VERSION 5.00",
        "Begin VB.Form Board ",
        "   Caption         =   \"Board\"",
        "   Begin VB.CommandButton Ok ",
        "      Caption         =   \"OK\"",
        "   End",
        "   Begin VB.CommandButton Choice ",
        "      Index           =   0",
        "   End",
        "   Begin VB.CommandButton Choice ",
        "      Index           =   1",
        "   End",
        "End",
        "Attribute VB_Name = \"Board\"",
        .. code]);

    // the lenses of a document that say which event calls a procedure: its header, its title, and where it goes, empty for a lens with no place.
    private async Task<string[]> HandlesAsync(string fileName, SupportedLanguage language)
    {
        var uri = DocumentUri.From(Path.Combine(Root, fileName));
        var lenses = await new CodeLensHandler(Workspace(language))
            .Handle(new CodeLensParams { TextDocument = new TextDocumentIdentifier(uri) }, CancellationToken.None);
        var lines = _documents.GetAllDocuments().Single(document => document.Id.Uri == uri).Text.Split("\r\n");

        return [.. lenses!
            .Where(lens => lens.Command?.Title.StartsWith(RefactoringTitles.Handles("", "").TrimEnd('.'), StringComparison.Ordinal) == true)
            .Select(lens => $"{lines[lens.Range.Start.Line]} | {lens.Command!.Title}"
                + (lens.Command.Name.Length == 0 ? string.Empty : $" -> {PlaceOf(lens.Command)}"))];
    }

    private string PlaceOf(Command command)
    {
        Assert.AreEqual(RefactoringCommands.GoToLocation, command.Name);
        var uri = DocumentUri.From(command.Arguments![0].ToObject<string>()!);
        var line = command.Arguments[1]["start"]!["line"]!.ToObject<int>();
        return _documents.GetAllDocuments().Single(document => document.Id.Uri == uri).Text.Split("\r\n")[line];
    }

    private static string Lens(string header, string className, string eventName, string? declaration = null)
        => $"{header} | {RefactoringTitles.Handles(className, eventName)}" + (declaration is null ? string.Empty : $" -> {declaration}");

    [TestMethod]
    public async Task AProcedureAnEventCalls_HasALensOfItsClassAndEvent_AndOneThatIsNamedLikeAHandlerAndIsNotCalled_HasNone()
    {
        Class("Source", "Public Event Fired()");
        Form(
            "Private WithEvents mSource As Source",
            "Private Sub Form_Load()", "End Sub",
            "Private Sub Ok_Click()", "End Sub",
            "Private Sub Choice_Click(Index As Integer)", "End Sub",
            "Private Sub Choice_DblClick()", "End Sub",
            "Private Sub Ok_KeyPress()", "End Sub",
            "Private Sub Ok_Nope()", "End Sub",
            "Private Sub mSource_Fired()", "End Sub",
            "Private Sub Helper()", "End Sub");

        CollectionAssert.AreEqual(new[]
        {
            Lens("Private Sub Form_Load()", "Form", "Load"),
            Lens("Private Sub Ok_Click()", "CommandButton", "Click"),
            Lens("Private Sub Choice_Click(Index As Integer)", "CommandButton", "Click"),
            Lens("Private Sub mSource_Fired()", "Source", "Fired", "Public Event Fired()"),
        }, await HandlesAsync("Board.frm", SupportedLanguages.VB6));
    }

    [TestMethod]
    public async Task AUserFormsOwnEvent_HasOneLens()
    {
        _references = ["MSForms"];
        // a UserForm keeps its controls in its .frx, so its designer is given.
        _designer = new FormDescriptor("Dialog", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string>(), []);
        Module("Dialog.frm",
            "VERSION 5.00",
            "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Dialog ",
            "   Caption         =   \"Dialog\"",
            "   OleObjectBlob   =   \"Dialog.frx\":0000",
            "End",
            "Attribute VB_Name = \"Dialog\"",
            "Private Sub UserForm_Initialize()", "End Sub");

        CollectionAssert.AreEqual(new[] { Lens("Private Sub UserForm_Initialize()", "UserForm", "Initialize") },
            await HandlesAsync("Dialog.frm", SupportedLanguages.VB6));
    }

    [TestMethod]
    [DataRow(0, DisplayName = "the first branch is dead")]
    [DataRow(1, DisplayName = "the second is")]
    public async Task ADeadBranch_HasNoLens_NeitherForItsProceduresNorForTheHandlersOfItsVariables(int dead)
    {
        Class("Source", "Public Event Fired()");
        var parse = Form(
            "#If Win64 Then", "Private WithEvents mFirst As Source", "#End If",
            "#If Win32 Then", "Private WithEvents mSecond As Source", "#End If",
            "#If Win64 Then", "Private Sub Ok_Click() ' one", "End Sub", "#End If",
            "#If Win32 Then", "Private Sub Ok_Click() ' two", "End Sub", "#End If",
            "Private Sub mFirst_Fired()", "End Sub",
            "Private Sub mSecond_Fired()", "End Sub");
        var blocks = parse.PrecompilerTrivia.SelectMany(node => node.Descendants().Prepend(node)).OfType<PrecompilerIfBlockStatementNode>().ToArray();
        _branches.Record(parse, [.. new[] { blocks[dead], blocks[dead + 2] }.Select(block => block.Children.OfType<PrecompilerTriviaNode>().First().SourceLocation)]);

        CollectionAssert.AreEqual(new[]
        {
            Lens(dead == 0 ? "Private Sub Ok_Click() ' two" : "Private Sub Ok_Click() ' one", "CommandButton", "Click"),
            Lens(dead == 0 ? "Private Sub mSecond_Fired()" : "Private Sub mFirst_Fired()", "Source", "Fired", "Public Event Fired()"),
        }, await HandlesAsync("Board.frm", SupportedLanguages.VB6));
    }

    // the click of a control array's control has the control's index: which declaration is compiled decides whether the event calls it.
    [TestMethod]
    [DataRow(0, true, DisplayName = "the one with the event's parameters is live")]
    [DataRow(1, false, DisplayName = "the one with none is")]
    public async Task AHandlerWrittenInTwoBranches_IsCheckedAsTheLiveOne(int dead, bool hasLens)
    {
        var parse = Form(
            "#If Win64 Then", "Private Sub Choice_Click()", "End Sub", "#End If",
            "#If Win32 Then", "Private Sub Choice_Click(Index As Integer)", "End Sub", "#End If");
        var blocks = parse.PrecompilerTrivia.SelectMany(node => node.Descendants().Prepend(node)).OfType<PrecompilerIfBlockStatementNode>().ToArray();
        _branches.Record(parse, [blocks[dead].Children.OfType<PrecompilerTriviaNode>().First().SourceLocation]);

        CollectionAssert.AreEqual(hasLens ? [Lens("Private Sub Choice_Click(Index As Integer)", "CommandButton", "Click")] : Array.Empty<string>(),
            await HandlesAsync("Board.frm", SupportedLanguages.VB6));
    }

    [TestMethod]
    public async Task AClassWithNoFormAndNoWithEventsVariable_HasNoLensOfAHandler()
    {
        Class("Plain", "Private Sub Class_Initialize()", "End Sub", "Private Sub Ok_Click()", "End Sub");

        Assert.IsEmpty(await HandlesAsync("Plain.cls", SupportedLanguages.VB6));
    }

    // an event of a library has no place to go to: a command with no name, which is the protocol's `"command": ""`.
    [TestMethod]
    public async Task TheLensOfALibrarysEvent_IsALabel()
    {
        Form("Private Sub Ok_Click()", "End Sub");
        var uri = DocumentUri.From(Path.Combine(Root, "Board.frm"));

        var lenses = await new CodeLensHandler(Workspace(SupportedLanguages.VB6))
            .Handle(new CodeLensParams { TextDocument = new TextDocumentIdentifier(uri) }, CancellationToken.None);

        var label = Assert.ContainsSingle(lenses!.Where(lens => lens.Command is not null));
        StringAssert.Contains(new LspSerializer().SerializeObject(label), "\"command\":\"\"", StringComparison.Ordinal);
    }
}
