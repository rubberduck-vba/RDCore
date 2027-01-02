using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Forms;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A rename of the server renames a symbol in every document of the workspace, in the text the client has: a program of the platform's BASIC is its lines.
/// </summary>
[TestClass]
public sealed class RenameServiceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-rename-ws");

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();

    [ClassInitialize]
    public static void RegisterTheFormReader(TestContext _) => FormDesigner.Register(FormXamlDocumentReader.Instance);

    private const string Helpers = """
        Attribute VB_Name = "Helpers"
        Public strTitle As String

        Public Sub Show()
            Debug.Print strTitle
        End Sub
        """;

    private const string Program = "5 Dim count As Long\r\n10 strTitle = \"Hello\"\r\n20 Debug.Print strTitle\r\n";

    public RenameServiceTests()
    {
        _documents.WorkspaceRoot.Returns(Root);
        var helpers = new WorkspaceDocument("Helpers.bas", Root, Helpers, version: 3);
        var program = new WorkspaceDocument("Main.rdc", Root, Program, version: 7);
        _documents.GetAllDocuments().Returns([helpers, program]);

        // the client has every document open, unless a test says otherwise.
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var document in new[] { helpers, program })
        {
            var uri = document.Id.Uri.ToUri();
            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(document))));
        }
    }

    private RenameService Sut(IWorkspaceProjects? projects = null, OpenFormDocuments? openForms = null, bool fileLevelStatements = false)
    {
        var source = new InMemoryLibrarySource();
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(source, [], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba", FileLevelStatements = fileLevelStatements } });
        projects ??= OneProject.Registry();
        return new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options, projects), libraries, options,
            NullLogger<RenameService>.Instance, projects, openForms: openForms);
    }

    private static Uri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName)).ToUri();

    [TestMethod]
    public async Task ARename_InAProgram_EditsItsLines_AndTheModulesOfTheWorkspace_AtTheirVersions()
    {
        var answer = await Sut().RenameAsync(Document("Main.rdc"), new Position(2, 15), "Title", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.Select(change => change.TextDocumentEdit!).ToList();
        var program = changes.Single(change => change.TextDocument.Uri.ToUri().AbsoluteUri == Document("Main.rdc").AbsoluteUri);
        var helpers = changes.Single(change => change.TextDocument.Uri.ToUri().AbsoluteUri == Document("Helpers.bas").AbsoluteUri);

        Assert.AreEqual(7, program.TextDocument.Version);
        CollectionAssert.AreEqual(new[] { new Range(1, 3, 1, 11), new Range(2, 15, 2, 23) }, program.Edits.Select(edit => edit.Range).ToArray(), "the lines of the program, not of its module");
        Assert.AreEqual(3, helpers.TextDocument.Version);
        CollectionAssert.AreEqual(new[] { new Range(1, 7, 1, 15), new Range(4, 16, 4, 24) }, helpers.Edits.Select(edit => edit.Range).ToArray());
        Assert.IsTrue(changes.SelectMany(change => change.Edits).All(edit => edit.NewText == "Title"));
    }

    // a document that is a module of no project is a project of its own, of its own module: a name of it is renamed there, and the module of the workspace
    // that declares one of the same name is another's.
    [TestMethod]
    public async Task ARename_InADocumentOfNoProject_EditsThatDocumentOnly()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "rdcore-rename-elsewhere", "Lone.bas");
        var lone = new WorkspaceDocument(elsewhere, string.Empty, "Public Sub Show()\r\nEnd Sub\r\n", version: 5) { Projects = [] };
        var uri = lone.Id.Uri.ToUri();
        _documents.GetOpenLoneDocuments().Returns([lone]);
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = lone; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(lone))));

        var answer = await Sut().RenameAsync(uri, new Position(0, 13), "Display", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.Select(change => change.TextDocumentEdit!).ToList();
        Assert.AreEqual(uri.AbsoluteUri, changes.Single().TextDocument.Uri.ToUri().AbsoluteUri, "Helpers' own Show is not renamed");
        Assert.AreEqual(5, changes.Single().TextDocument.Version);
        CollectionAssert.AreEqual(new[] { new Range(0, 11, 0, 15) }, changes.Single().Edits.Select(edit => edit.Range).ToArray());
    }

    // a module the client never opened has no version the client knows: its edits name none, as null on the wire, and are of the file as it is on disk.
    [TestMethod]
    public async Task ARename_ThatEditsAModuleTheClientHasNotOpened_NamesNoVersionForIt()
    {
        _documents.IsOpen(Arg.Is<TextDocumentIdentifier>(id => id.Uri.ToUri().AbsoluteUri == Document("Helpers.bas").AbsoluteUri)).Returns(false);

        var answer = await Sut().RenameAsync(Document("Main.rdc"), new Position(2, 15), "Title", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.Select(change => change.TextDocumentEdit!).ToList();
        var program = changes.Single(change => change.TextDocument.Uri.ToUri().AbsoluteUri == Document("Main.rdc").AbsoluteUri);
        var helpers = changes.Single(change => change.TextDocument.Uri.ToUri().AbsoluteUri == Document("Helpers.bas").AbsoluteUri);
        Assert.AreEqual(7, program.TextDocument.Version, "the module the client has open, at its version");
        Assert.IsNull(helpers.TextDocument.Version);
        Assert.HasCount(2, helpers.Edits, "the module is renamed all the same");

        var wire = Newtonsoft.Json.Linq.JObject.Parse(new RDCore.SDK.Server.Serialization.PullDiagnosticsLspSerializer().SerializeObject(helpers));
        Assert.IsTrue(((Newtonsoft.Json.Linq.JObject)wire["textDocument"]!).TryGetValue("version", out var version), wire.ToString());
        Assert.AreEqual(Newtonsoft.Json.Linq.JTokenType.Null, version!.Type, "null, as LSP 3.17 says, and not left out");
    }

    [TestMethod]
    public async Task ARename_OfANameABlockWrites_EditsTheBlocksFile()
    {
        var helpers = new WorkspaceDocument("Helpers.bas", Root,
            "Attribute VB_Name = \"Helpers\"\r\nPublic Function Twice(x As Long) As Long\r\n    Twice = x * 2\r\nEnd Function\r\n", version: 1);
        var extra = new WorkspaceDocument("Extra.bas", Root,
            $"Attribute VB_Name = \"Extra\"\r\nModule Other\r\n    Sub Show()\r\n        Debug.Print Twice(2)\r\n    End Sub\r\nEnd Module\r\n", version: 1);
        _documents.GetAllDocuments().Returns([helpers, extra]);
        foreach (var document in new[] { helpers, extra })
        {
            var uri = document.Id.Uri.ToUri();
            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(FileLevelStatementsOn.Parser().Parse(uri, ParsingClientService.ModuleSourceOf(document))));
        }

        var answer = await Sut(fileLevelStatements: true).RenameAsync(Document("Helpers.bas"), new Position(1, 17), "Double2", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        Assert.HasCount(2, answer.Value.DocumentChanges!.ToList());
    }

    [TestMethod]
    public async Task APreparedRename_SaysTheNameAsItIsDeclared()
    {
        var answer = await Sut().PrepareAsync(Document("Main.rdc"), new Position(1, 5), CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        Assert.AreEqual(new Range(1, 3, 1, 11), answer.Value.Range);
        Assert.AreEqual("strTitle", answer.Value.Placeholder);
    }

    [TestMethod]
    public async Task ARefusedRename_SaysWhere_TheWayTheProgramNumbersItsLines()
    {
        var culture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try
        {
            var answer = await Sut().RenameAsync(Document("Helpers.bas"), new Position(1, 9), "count", CancellationToken.None);

            Assert.IsNull(answer.Value);
            Assert.AreEqual("'count' already means Main.Main.count at Main.rdc 10: the rename would change what the code refers to.", answer.Refusal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }

    [TestMethod]
    public async Task AModuleNamedLikeItsFile_IsRenamedWithItsFile_AfterItsTextIsEdited()
    {
        // the VB_Name of Helpers.bas, renamed from its own attribute.
        var answer = await Sut().RenameAsync(Document("Helpers.bas"), new Position(0, 22), "Tools", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.ToList();
        var helpers = changes.Single(change => change.IsTextDocumentEdit).TextDocumentEdit!;
        Assert.AreEqual(Document("Helpers.bas").AbsoluteUri, helpers.TextDocument.Uri.ToUri().AbsoluteUri);
        Assert.AreEqual(new Range(0, 21, 0, 28), helpers.Edits.Single().Range);
        Assert.IsTrue(changes[^1].IsRenameFile, "the file is renamed last, once the edits of its text are made");
        Assert.AreEqual(Document("Tools.bas").AbsoluteUri, changes[^1].RenameFile!.NewUri.ToUri().AbsoluteUri);
        Assert.AreEqual(true, changes[^1].RenameFile!.Options?.IgnoreIfExists, "a file of that name is left as it is");

        // VS Code skips the rename onto a file that exists only when the options it is sent have no overwrite at all.
        var sent = Newtonsoft.Json.Linq.JObject.Parse(new OmniSharp.Extensions.LanguageServer.Protocol.Serialization.LspSerializer().SerializeObject(changes[^1].RenameFile!));
        Assert.IsNull(sent["options"]!["overwrite"], sent.ToString());
    }

    [TestMethod]
    public async Task AForm_IsRenamedWithItsBinaryFile_AndItsDesignerNamesTheRenamedOne()
    {
        const string text = "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Dialog\r\n   Caption = \"Dialog\"\r\n   OleObjectBlob = \"Dialog.frx\":0000\r\nEnd\r\n"
            + "Attribute VB_Name = \"Dialog\"\r\nPublic Sub Go()\r\nEnd Sub\r\n";
        var dialog = new WorkspaceDocument("Dialog.frm", Root, text, version: 1);
        var all = _documents.GetAllDocuments().ToList();
        _documents.GetAllDocuments().Returns([.. all, dialog]);
        var uri = dialog.Id.Uri.ToUri();
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = dialog; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(dialog))));

        var answer = await Sut().RenameAsync(Document("Dialog.frm"), new Position(5, 22), "Prompt", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.ToList();
        var renames = changes.Where(change => change.IsRenameFile).Select(change => change.RenameFile!).ToList();
        CollectionAssert.AreEqual(
            new[] { (Document("Dialog.frm").AbsoluteUri, Document("Prompt.frm").AbsoluteUri), (Document("Dialog.frx").AbsoluteUri, Document("Prompt.frx").AbsoluteUri) },
            renames.Select(rename => (rename.OldUri.ToUri().AbsoluteUri, rename.NewUri.ToUri().AbsoluteUri)).ToArray());
        Assert.IsTrue(renames.All(rename => rename.Options is { Overwrite: false, IgnoreIfExists: false }), "neither file is renamed over one that exists");
        var named = changes[^1].TextDocumentEdit!;
        Assert.AreEqual(Document("Prompt.frm").AbsoluteUri, named.TextDocument.Uri.ToUri().AbsoluteUri, "the renamed designer names the renamed binary file");
        Assert.AreEqual((new Range(3, 20, 3, 30), "Prompt.frx"), (named.Edits.Single().Range, named.Edits.Single().NewText));
        var designer = changes.First(change => change.IsTextDocumentEdit).TextDocumentEdit!;
        Assert.IsTrue(designer.Edits.Any(edit => edit.Range.Start.Line == 1 && edit.NewText == "Prompt"), "the designer's Begin line");
    }

    // VB6 cites a long text in a .frx as $"Board.frx":0000.
    [TestMethod]
    public async Task AVisualBasic6FormWhoseFrxHoldsOnlyALongText_IsRenamedWithIt_AndStillCitesItWithItsDollarSign()
    {
        const string text = "VERSION 5.00\r\nBegin VB.Form Board\r\n   Begin VB.TextBox Notes\r\n      Text            =   $\"Board.frx\":0000\r\n   End\r\nEnd\r\n"
            + "Attribute VB_Name = \"Board\"\r\nPublic Sub Go()\r\nEnd Sub\r\n";
        var board = new WorkspaceDocument("Board.frm", Root, text, version: 1);
        var all = _documents.GetAllDocuments().ToList();
        _documents.GetAllDocuments().Returns([.. all, board]);
        var uri = board.Id.Uri.ToUri();
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = board; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(board))));
        byte[] frx = [5, 0, 0, 0, .. "Notes"u8];
        var files = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Path.Combine(Root, "Board.frm")] = new(text),
            [Path.Combine(Root, "Board.frx")] = new(frx),
        });

        var answer = await Sut().RenameAsync(Document("Board.frm"), new Position(6, 22), "Panel", CancellationToken.None);
        Assert.IsNotNull(answer.Value, answer.Refusal);
        var applied = await new WorkspaceEditFiles(files, ModuleFileText.DefaultAnsiCodePage).ApplyAsync(answer.Value, _ => 1, CancellationToken.None);

        Assert.IsTrue(applied.Applied, applied.FailureReason);
        CollectionAssert.AreEquivalent(new[] { "Panel.frm", "Panel.frx" }, files.AllFiles.Select(Path.GetFileName).ToArray());
        CollectionAssert.AreEqual(frx, files.File.ReadAllBytes(Path.Combine(Root, "Panel.frx")));
        StringAssert.Contains(files.File.ReadAllText(Path.Combine(Root, "Panel.frm")), "Text            =   $\"Panel.frx\":0000");
    }

    [TestMethod]
    public async Task AnRDFormsForm_IsRenamedWithItsDocument_WhichNamesTheForm()
    {
        const string xaml = "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Board\" Caption=\"Board\">\n</Form>\n";
        var board = new WorkspaceDocument("Board.rdform", Root, "Attribute VB_Name = \"Board\"\r\nPublic Sub Go()\r\nEnd Sub\r\n", version: 1)
        {
            Companion = System.Text.Encoding.UTF8.GetBytes(xaml),
        };
        var all = _documents.GetAllDocuments().ToList();
        _documents.GetAllDocuments().Returns([.. all, board]);
        var uri = board.Id.Uri.ToUri();
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = board; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(board))));

        var answer = await Sut().RenameAsync(Document("Board.rdform"), new Position(0, 22), "Panel", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var renames = answer.Value.DocumentChanges!.Where(change => change.IsRenameFile).Select(change => change.RenameFile!).ToList();
        CollectionAssert.AreEqual(
            new[] { (Document("Board.rdform").AbsoluteUri, Document("Panel.rdform").AbsoluteUri), (Document("Board.xaml").AbsoluteUri, Document("Panel.xaml").AbsoluteUri) },
            renames.Select(rename => (rename.OldUri.ToUri().AbsoluteUri, rename.NewUri.ToUri().AbsoluteUri)).ToArray());
        Assert.IsTrue(renames.All(rename => rename.Options is { Overwrite: false, IgnoreIfExists: false }), "neither file is renamed over one that exists");
        Assert.IsFalse(answer.Value.DocumentChanges!.SkipWhile(change => !change.IsRenameFile).Any(change => change.IsTextDocumentEdit),
            "the texts are edited before their files are renamed");

        // a client that renames no file keeps the names of the files, and its document still names the form as the module is named.
        var named = answer.Value.WithoutFileRenames().DocumentChanges!.Select(change => change.TextDocumentEdit!)
            .Single(change => change.TextDocument.Uri.ToUri().AbsoluteUri == Document("Board.xaml").AbsoluteUri).Edits.Single();
        var start = xaml.IndexOf("Name=\"Board", StringComparison.Ordinal) + "Name=\"".Length;
        Assert.AreEqual((new Range(0, start, 0, start + "Board".Length), "Panel"), (named.Range, named.NewText));
    }

    // the .xaml of the form Board as it is saved, and as the client has it: a comment line is added, and the name is further along its line.
    private const string SavedXaml = "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Board\" Caption=\"Board\">\n</Form>\n";
    private const string OpenXaml = "<!-- mine -->\n<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Caption=\"Board game\" Name=\"Board\">\n</Form>\n";

    // an RDForms form of a name, with the saved text of its .xaml, which the client may have open with another.
    private OpenFormDocuments Form(string name, string saved, string? open)
    {
        var form = new WorkspaceDocument(name + ".rdform", Root, "Attribute VB_Name = \"" + name + "\"\r\nPublic Sub Go()\r\nEnd Sub\r\n", version: 1)
        {
            Companion = System.Text.Encoding.UTF8.GetBytes(saved),
        };
        var all = _documents.GetAllDocuments().ToList();
        _documents.GetAllDocuments().Returns([.. all, form]);
        var uri = form.Id.Uri.ToUri();
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = form; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(form))));

        var openForms = new OpenFormDocuments(NullLogger<OpenFormDocuments>.Instance);
        if (open is not null)
        {
            openForms.Opened(DocumentUri.From(Document(name + ".xaml")), open, 4);
        }

        return openForms;
    }

    // the one edit of the form's .xaml that a rename of the form makes, and the version it names.
    private async Task<(Range Range, string NewText, int? Version)> XamlEditAsync(string name, string newName, OpenFormDocuments openForms)
    {
        var answer = await Sut(openForms: openForms).RenameAsync(Document(name + ".rdform"), new Position(0, 22), newName, CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var edit = answer.Value.DocumentChanges!.Where(change => change.IsTextDocumentEdit).Select(change => change.TextDocumentEdit!)
            .Single(change => change.TextDocument.Uri.ToUri().AbsoluteUri == Document(name + ".xaml").AbsoluteUri);
        var named = edit.Edits.Single();
        return (named.Range, named.NewText, edit.TextDocument.Version);
    }

    // where the text writes the form's name, on the line given.
    private static Range NameRange(string text, int line, string name)
    {
        var start = text.Split('\n')[line].IndexOf("Name=\"" + name, StringComparison.Ordinal) + "Name=\"".Length;
        return new Range(line, start, line, start + name.Length);
    }

    [TestMethod]
    public async Task AnRDFormsForm_IsRenamedInTheOpenTextOfItsDocument()
    {
        var openForms = Form("Board", SavedXaml, OpenXaml);

        var edit = await XamlEditAsync("Board", "Panel", openForms);

        Assert.AreEqual((NameRange(OpenXaml, 1, "Board"), "Panel", (int?)4), edit);
    }

    [TestMethod]
    public async Task AnRDFormsForm_RenamedTwiceBeforeASave_IsRenamedInItsDocumentBothTimes()
    {
        var open = OpenXaml.Replace("Name=\"Board\"", "Name=\"Panel\"");
        var openForms = Form("Panel", SavedXaml, open);

        var edit = await XamlEditAsync("Panel", "Score", openForms);

        Assert.AreEqual((NameRange(open, 1, "Panel"), "Score", (int?)4), edit);
    }

    [TestMethod]
    public async Task AnRDFormsForm_WhoseDocumentWasClosed_IsRenamedInTheSavedText()
    {
        var openForms = Form("Board", SavedXaml, OpenXaml);
        openForms.Closed(DocumentUri.From(Document("Board.xaml")));

        var edit = await XamlEditAsync("Board", "Panel", openForms);

        Assert.AreEqual((NameRange(SavedXaml, 0, "Board"), "Panel", (int?)null), edit);
    }

    [TestMethod]
    public async Task AnRDFormsForm_WhoseDocumentIsOpenAndHasNoSavedFile_IsRenamedInTheOpenText()
    {
        var openForms = Form("Board", saved: string.Empty, OpenXaml);

        var edit = await XamlEditAsync("Board", "Panel", openForms);

        Assert.AreEqual((NameRange(OpenXaml, 1, "Board"), "Panel", (int?)4), edit);
    }

    [TestMethod]
    public async Task AProject_IsRenamedInItsQualifiers_AndInItsProjectFile()
    {
        const string text = "Attribute VB_Name = \"Caller\"\r\nPublic Sub Go()\r\n    Billing.Helpers.Show\r\nEnd Sub\r\n";
        var caller = new WorkspaceDocument("Caller.bas", Root, text, version: 2);
        var all = _documents.GetAllDocuments().ToList();
        _documents.GetAllDocuments().Returns([.. all, caller]);
        var uri = caller.Id.Uri.ToUri();
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = caller; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(caller))));

        var projects = Substitute.For<IWorkspaceProjects>();
        projects.Projects.Returns([new WorkspaceProject(Root, new ProjectFile(Root, new RDCoreProject { Name = "Billing" }))]);
        projects.Folders.Returns(new WorkspaceFolders([]));
        var projectFile = Path.Combine(Root, ProjectFile.FileName);
        Directory.CreateDirectory(Root);
        File.WriteAllText(projectFile, "{\r\n  \"Version\": \"1.4\",\r\n  \"ProjectInfo\": {\r\n    \"Name\": \"Billing\"\r\n  }\r\n}\r\n");
        try
        {
            var answer = await Sut(projects).RenameAsync(Document("Caller.bas"), new Position(2, 6), "Invoicing", CancellationToken.None);

            Assert.IsNotNull(answer.Value, answer.Refusal);
            var changes = answer.Value.DocumentChanges!.Select(change => change.TextDocumentEdit!).ToList();
            var qualifier = changes.Single(change => change.TextDocument.Uri.ToUri().AbsoluteUri == Document("Caller.bas").AbsoluteUri);
            Assert.AreEqual((new Range(2, 4, 2, 11), "Invoicing"), (qualifier.Edits.Single().Range, qualifier.Edits.Single().NewText));
            var project = changes.Single(change => change.TextDocument.Uri == DocumentUri.FromFileSystemPath(projectFile));
            Assert.AreEqual((new Range(3, 13, 3, 20), "Invoicing"), (project.Edits.Single().Range, project.Edits.Single().NewText), "the name the project file writes");
        }
        finally
        {
            File.Delete(projectFile);
        }
    }

    // a UserForm whose .frx (the fixture's, which has an OkButton) is on disk beside it, as the server read it; with Microsoft Forms referenced.
    private (RenameService Rename, MockFileSystem Files, string Frx) UserForm(string code, string companion = "ExampleView.frx")
    {
        var bytes = UnattendedRunTests.Fixture(companion);
        var text = "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Dialog \r\n   Caption         =   \"Dialog\"\r\n"
            + "   OleObjectBlob   =   \"Dialog.frx\":0000\r\nEnd\r\nAttribute VB_Name = \"Dialog\"\r\nOption Explicit\r\n" + code;
        var dialog = new WorkspaceDocument("Dialog.frm", Root, text, version: 1) { Companion = bytes };
        var all = _documents.GetAllDocuments().ToList();
        _documents.GetAllDocuments().Returns([.. all, dialog]);
        var uri = dialog.Id.Uri.ToUri();
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = dialog; return true; });
        var parse = new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(dialog));
        var designer = FormDesigner.Read(text, UnattendedRunTests.Fixture("ExampleView.frx"));
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse with { Designer = designer }));

        var frx = Path.Combine(Root, "Dialog.frx");
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [frx] = new(bytes) });
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(call.Arg<Uri>(),
            ReferencedLibraries.Load(ShippedLibrariesTests.Platform, ["MSForms"], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var rename = new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options), libraries, options,
            NullLogger<RenameService>.Instance, OneProject.Registry(), stagedFiles: new StagedFiles(files));
        return (rename, files, frx);
    }

    private const string OkCode = "Private Sub OkButton_Click()\r\n    OkButton.Caption = \"Done\"\r\nEnd Sub\r\n";

    // a client that applies an edit's renames and deletes, and undoes it whole when one fails.
    private static readonly ClientCapabilities Undoing = new()
    {
        Workspace = new WorkspaceClientCapabilities { WorkspaceEdit = WorkspaceEditFiles.Capability },
    };

    private static string[] ControlNames(byte[] frx) => [.. MSFormsReader.Read(frx).Form.DescendantsAndSelf().Skip(1).Select(control => control.Name)];

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AUserFormControl_IsRenamedInTheFormsFrx_WhichTheEditReplacesBeforeItEditsTheCode()
    {
        var (rename, files, frx) = UserForm(OkCode);

        var answer = await rename.RenameAsync(Document("Dialog.frm"), new Position(8, 6), "Accept", CancellationToken.None, Undoing);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.ToList();
        var (setAside, putInPlace, removed) = (changes[0].RenameFile!, changes[1].RenameFile!, changes[^1].DeleteFile!);
        Assert.AreEqual(Document("Dialog.frx").AbsoluteUri, setAside.OldUri.ToUri().AbsoluteUri, "the .frx is set aside first");
        Assert.AreEqual(Document("Dialog.frx").AbsoluteUri, putInPlace.NewUri.ToUri().AbsoluteUri, "then the staged file is put in its place");
        Assert.AreEqual(setAside.NewUri, removed.Uri, "and what was set aside is deleted last");
        Assert.IsTrue(changes.Skip(2).SkipLast(1).All(change => change.IsTextDocumentEdit), "the code is edited in between");
        Assert.IsTrue(
            new[] { setAside, putInPlace }.All(each => each.Options is { Overwrite: false, IgnoreIfExists: false }), "no file is renamed over another");

        var staged = files.File.ReadAllBytes(putInPlace.OldUri.GetFileSystemPath());
        CollectionAssert.Contains(ControlNames(staged), "Accept");
        CollectionAssert.DoesNotContain(ControlNames(staged), "OkButton");
        CollectionAssert.AreEqual(
            UnattendedRunTests.Fixture("ExampleView.frx"), files.File.ReadAllBytes(frx), "the .frx is as it was until the edit is applied");
        var code = changes.Where(change => change.IsTextDocumentEdit).SelectMany(change => change.TextDocumentEdit!.Edits)
            .Select(edit => (edit.Range.Start.Line, edit.NewText));
        CollectionAssert.AreEquivalent(new[] { (7, "Accept"), (8, "Accept") }, code.ToArray(), "the handler and the code that names the control");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AUserFormControl_AppliedByAClientThatUndoes_IsRenamedInEveryFile()
    {
        var (rename, files, frx) = UserForm(OkCode);
        var frm = Path.Combine(Root, "Dialog.frm");
        files.AddFile(frm, new MockFileData(_documents.GetAllDocuments().Single(document => document.FileName == "Dialog.frm").Text));

        var edit = (await rename.RenameAsync(Document("Dialog.frm"), new Position(8, 6), "Accept", CancellationToken.None, Undoing)).Value!;
        var applied = await new WorkspaceEditFiles(files, ModuleFileText.DefaultAnsiCodePage).ApplyAsync(edit, _ => 1, CancellationToken.None);

        Assert.IsTrue(applied.Applied, applied.FailureReason);
        CollectionAssert.Contains(ControlNames(files.File.ReadAllBytes(frx)), "Accept");
        StringAssert.Contains(files.File.ReadAllText(frm), "Private Sub Accept_Click()\r\n    Accept.Caption");
        CollectionAssert.AreEquivalent(new[] { "Dialog.frm", "Dialog.frx" }, files.AllFiles.Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public async Task AUserFormControl_IsNotRenamedForAClientThatCannotUndoAFileChange()
    {
        var (rename, files, _) = UserForm(OkCode);
        var textOnly = new ClientCapabilities
        {
            Workspace = new WorkspaceClientCapabilities
            {
                WorkspaceEdit = new WorkspaceEditCapability
                {
                    DocumentChanges = true,
                    ResourceOperations = WorkspaceEditFiles.Capability.ResourceOperations,
                    FailureHandling = FailureHandlingKind.TextOnlyTransactional,
                },
            },
        };

        var prepared = await rename.PrepareAsync(Document("Dialog.frm"), new Position(8, 6), CancellationToken.None, textOnly);
        var renamed = await rename.RenameAsync(Document("Dialog.frm"), new Position(8, 6), "Accept", CancellationToken.None);

        Assert.AreEqual(RefactoringTitles.RenameRefusal(RenameRefusalKind.FileChangeNotUndoable, "OkButton"), prepared.Refusal);
        Assert.AreEqual(prepared.Refusal, renamed.Refusal, "nor for a client whose capabilities are not known");
        Assert.AreEqual(1, files.AllFiles.Count(), "nothing is staged");
    }

    [TestMethod]
    public async Task AUserFormControl_WhoseFrxChangedSinceItWasRead_IsNotRenamed()
    {
        var (rename, files, frx) = UserForm(OkCode);
        files.File.WriteAllBytes(frx, [1, 2, 3]);

        var answer = await rename.RenameAsync(Document("Dialog.frm"), new Position(8, 6), "Accept", CancellationToken.None, Undoing);

        Assert.AreEqual(RefactoringTitles.RenameRefusal(RenameRefusalKind.UserFormControl, "OkButton"), answer.Refusal);
        Assert.AreEqual(1, files.AllFiles.Count(), "nothing is staged");
    }

    [TestMethod]
    public async Task AUserFormControl_ThatItsFrxDoesNotHave_IsRefusedWithTheWritersReason()
    {
        // the designer as the form was parsed, and a .frx that has no OkButton, as the server read it since.
        var (rename, files, _) = UserForm(OkCode, companion: "ExampleDynamicView.frx");

        var answer = await rename.RenameAsync(Document("Dialog.frm"), new Position(8, 6), "Accept", CancellationToken.None, Undoing);

        var reason = Assert.ThrowsExactly<ArgumentException>(()
            => MSFormsWriter.RenameControl(UnattendedRunTests.Fixture("ExampleDynamicView.frx"), "OkButton", "Accept")).Message;
        Assert.IsNull(answer.Value);
        Assert.AreEqual(RefactoringTitles.RenameRefusal(RenameRefusalKind.UserFormControlNotWritten, "OkButton", reason), answer.Refusal);
        Assert.AreEqual(1, files.AllFiles.Count(), "nothing is staged");
    }

    // ---- a control of an RDForms form ----

    // Text1, and the control array Choice.
    private const string BoardXaml = "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Board\">\n"
        + "  <TextBox Name=\"Text1\" />\n"
        + "  <CommandButton Name=\"Choice\" Index=\"0\" />\n"
        + "  <CommandButton Name=\"Choice\" Index=\"1\" />\n"
        + "</Form>\n";

    private const string BoardCode = "Attribute VB_Name = \"Board\"\r\nAttribute VB_PredeclaredId = True\r\nOption Explicit\r\n"
        + "Private Sub Text1_Changed()\r\nEnd Sub\r\n"
        + "Private Sub Choice_Click(Index As Integer)\r\n    Choice(Index).Caption = Text1.Tag\r\nEnd Sub\r\n";

    private static readonly Lazy<ReferencedLibraries> RDForms = new(()
        => LibrarySymbolProvider.Load(ShippedLibrariesTests.Platform, [new RDCoreReference { Name = "RDForms" }], SupportedLanguages.VB6));

    // the RDForms form Board, whose parse has the controls of the saved text of its .xaml, which the client may have open with another; and another module.
    private OpenFormDocuments Board(string code = BoardCode, string saved = BoardXaml, string? open = null, WorkspaceDocument? other = null)
    {
        var form = new WorkspaceDocument("Board.rdform", Root, code, version: 1) { Companion = System.Text.Encoding.UTF8.GetBytes(saved) };
        WorkspaceDocument[] documents = other is null ? [form] : [form, other];
        _documents.GetAllDocuments().Returns(documents);
        foreach (var document in documents)
        {
            var held = document;
            var uri = held.Id.Uri.ToUri();
            var parse = new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(held));
            if (held == form)
            {
                parse = parse with { Designer = FormXamlDocumentReader.DescriptorOf(saved) };
            }

            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = held; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
        }

        var openForms = new OpenFormDocuments(NullLogger<OpenFormDocuments>.Instance);
        if (open is not null)
        {
            openForms.Opened(DocumentUri.From(Document("Board.xaml")), open, 4);
        }

        return openForms;
    }

    private RenameService BoardSut(OpenFormDocuments openForms, WorkspaceCompositionCache? compositions = null, KeptProjects? kept = null)
    {
        // the same symbols at each request, as the server's service keeps them.
        IReadOnlyList<Symbol>? symbols = null;
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => symbols ??= [.. new LibrarySymbolProvider(call.Arg<Uri>(), RDForms.Value, true).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = SupportedLanguages.VB6.Id } });
        return new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options), libraries, options,
            NullLogger<RenameService>.Instance, OneProject.Registry(), compositions, openForms: openForms, keptProjects: kept);
    }

    private Task<RenameAnswer<WorkspaceEdit>> RenameAsync(OpenFormDocuments openForms, string fileName, int line, int character, string newName)
        => BoardSut(openForms).RenameAsync(Document(fileName), new Position(line, character), newName, CancellationToken.None);

    // a file's text once the rename's edits of it are made, and the version they name.
    private static (string Text, int? Version) Edited(RenameAnswer<WorkspaceEdit> answer, string fileName, string text)
    {
        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.Select(change => change.TextDocumentEdit!)
            .Single(change => change.TextDocument.Uri.ToUri().AbsoluteUri == Document(fileName).AbsoluteUri);
        var lines = text.Split('\n');
        foreach (var edit in changes.Edits.OrderByDescending(edit => edit.Range.Start.Line).ThenByDescending(edit => edit.Range.Start.Character))
        {
            var line = lines[edit.Range.Start.Line];
            lines[edit.Range.Start.Line] = line[..edit.Range.Start.Character] + edit.NewText + line[edit.Range.End.Character..];
        }

        return (string.Join('\n', lines), changes.TextDocument.Version);
    }

    // a refusal's sentence up to the first thing it says besides the name, in the language the test runs in.
    private static string StartOf(RenameRefusalKind kind, string name) => RefactoringTitles.RenameRefusal(kind, name, "\u0001", "\u0001").Split('\u0001')[0];

    private static string WithTextBox(string name) => BoardXaml.Replace("</Form>", "  <TextBox Name=\"" + name + "\" />\n</Form>");

    [TestMethod]
    [DataRow("Text1", 29, "Title", DisplayName = "a control")]
    [DataRow("Choice", 5, "Answer", DisplayName = "each element of a control array")]
    public async Task AnRDFormsControl_IsRenamedInItsDocument(string name, int character, string newName)
    {
        var answer = await RenameAsync(Board(), "Board.rdform", 6, character, newName);

        Assert.AreEqual((BoardXaml.Replace("Name=\"" + name + "\"", "Name=\"" + newName + "\""), (int?)null), Edited(answer, "Board.xaml", BoardXaml));
        Assert.AreEqual(BoardCode.Replace(name, newName), Edited(answer, "Board.rdform", BoardCode).Text);
    }

    [TestMethod]
    public async Task AMenuOfAnRDFormsForm_IsRenamedWhereAContextMenuNamesIt()
    {
        var saved = BoardXaml.Replace("<TextBox Name=\"Text1\" />", "<TextBox Name=\"Text1\" ContextMenu=\"Edit\" />")
            .Replace("</Form>", "  <Menu Name=\"Edit\" Caption=\"Edit\" />\n</Form>");
        var code = BoardCode + "Private Sub Mark()\r\n    Edit.Enabled = False\r\nEnd Sub\r\n";

        var answer = await RenameAsync(Board(code, saved), "Board.rdform", 9, 5, "Popup");

        Assert.AreEqual(saved.Replace("Name=\"Edit\"", "Name=\"Popup\"").Replace("ContextMenu=\"Edit\"", "ContextMenu=\"Popup\""),
            Edited(answer, "Board.xaml", saved).Text);
        Assert.AreEqual(code.Replace("Edit.Enabled", "Popup.Enabled"), Edited(answer, "Board.rdform", code).Text);
    }

    [TestMethod]
    public async Task AnRDFormsControl_NamedInAnotherModule_IsRenamedThere()
    {
        const string caller = "Attribute VB_Name = \"Caller\"\r\nPublic Sub Fill()\r\n    Board.Text1.Tag = 1\r\nEnd Sub\r\n";
        var code = BoardCode + "Private Sub Mark()\r\n    Me.Text1.Tag = 2\r\nEnd Sub\r\n";
        var openForms = Board(code, other: new WorkspaceDocument("Caller.bas", Root, caller, version: 1));

        var answer = await RenameAsync(openForms, "Caller.bas", 2, 11, "Title");

        Assert.AreEqual(caller.Replace("Text1", "Title"), Edited(answer, "Caller.bas", caller).Text);
        Assert.AreEqual(code.Replace("Text1", "Title"), Edited(answer, "Board.rdform", code).Text);
    }

    [TestMethod]
    public async Task AnRDFormsControl_AddedInTheOpenDocument_IsRenamed()
    {
        var open = WithTextBox("Text2");
        var openForms = Board(BoardCode + "Private Sub Mark()\r\n    Text2.Tag = 1\r\nEnd Sub\r\n", open: open);

        var answer = await RenameAsync(openForms, "Board.rdform", 9, 5, "Extra");

        Assert.AreEqual((open.Replace("Text2", "Extra"), (int?)4), Edited(answer, "Board.xaml", open));
    }

    [TestMethod]
    public async Task AnRDFormsControl_RenamedTwiceBeforeASave_IsRenamedBothTimes()
    {
        var open = BoardXaml.Replace("Text1", "Title");
        var code = BoardCode.Replace("Text1", "Title");
        var openForms = Board(code, open: open);

        var answer = await RenameAsync(openForms, "Board.rdform", 6, 29, "Score");

        Assert.AreEqual((open.Replace("Title", "Score"), (int?)4), Edited(answer, "Board.xaml", open));
        Assert.AreEqual(code.Replace("Title", "Score"), Edited(answer, "Board.rdform", code).Text);
    }

    [TestMethod]
    public async Task AnRDFormsControl_IsNotRenamedToTheNameOfOneAddedInTheOpenDocument()
    {
        var answer = await RenameAsync(Board(open: WithTextBox("Title")), "Board.rdform", 6, 29, "Title");

        Assert.IsNull(answer.Value);
        StringAssert.StartsWith(answer.Refusal, StartOf(RenameRefusalKind.Conflict, "Title"));
    }

    [TestMethod]
    public async Task AnRDFormsControl_RemovedFromTheOpenDocument_IsNotRenamed()
    {
        var openForms = Board(open: BoardXaml.Replace("  <TextBox Name=\"Text1\" />\n", string.Empty));

        var answer = await RenameAsync(openForms, "Board.rdform", 6, 29, "Title");

        Assert.IsNull(answer.Value);
        Assert.IsTrue(new[] { RenameRefusalKind.Unresolved, RenameRefusalKind.NotDeclaredByWorkspace }
            .Any(kind => answer.Refusal!.StartsWith(StartOf(kind, "Text1"), StringComparison.Ordinal)), answer.Refusal);
    }

    [TestMethod]
    public async Task AnRDFormsControl_WhoseOpenDocumentCannotBeRead_IsRefused()
    {
        var openForms = Board(open: BoardXaml.Replace("<TextBox Name=\"Text1\" />", "<TextBox Name=\"Text1\""));

        var answer = await RenameAsync(openForms, "Board.rdform", 6, 29, "Title");

        Assert.IsNull(answer.Value);
        Assert.AreEqual(RefactoringTitles.RenameRefusal(RenameRefusalKind.FormDocumentNotRead, "Text1", "Board.xaml"), answer.Refusal);
    }

    [TestMethod]
    public async Task AnRDFormsControl_IsRenamedForAClientThatCannotUndoAFileChange()
    {
        var sut = BoardSut(Board());

        var prepared = await sut.PrepareAsync(Document("Board.rdform"), new Position(6, 29), CancellationToken.None);
        var renamed = await sut.RenameAsync(Document("Board.rdform"), new Position(6, 29), "Title", CancellationToken.None);

        Assert.IsNull(prepared.Refusal);
        Assert.IsNotNull(renamed.Value, renamed.Refusal);
    }

    [TestMethod]
    public async Task AnRDFormsControl_NamedAsItsForm_LeavesTheFormsName()
    {
        var saved = BoardXaml.Replace("Text1", "Board");
        var code = BoardCode.Replace("Text1_Changed", "Board_Changed").Replace("Text1.Tag", "Board.Tag");

        var answer = await RenameAsync(Board(code, saved), "Board.rdform", 3, 13, "Title");

        Assert.AreEqual(saved.Replace("<TextBox Name=\"Board\"", "<TextBox Name=\"Title\""), Edited(answer, "Board.xaml", saved).Text);
    }

    [TestMethod]
    public async Task AnOpenDocument_IsReadOnceForTheSameText()
    {
        var compositions = new WorkspaceCompositionCache();
        var sut = BoardSut(Board(open: "<!-- mine -->\n" + BoardXaml), compositions);

        await sut.PrepareAsync(Document("Board.rdform"), new Position(6, 29), CancellationToken.None);
        var again = await sut.PrepareAsync(Document("Board.rdform"), new Position(6, 29), CancellationToken.None);

        Assert.IsNotNull(again.Value, again.Refusal);
        Assert.AreEqual(1, compositions.Composed);
    }

    // the sync composes the saved form: the open one is kept beside that composition, and neither takes the place of the other.
    [TestMethod]
    public async Task AnOpenDocument_LeavesTheCompositionOfTheSavedForm()
    {
        var compositions = new WorkspaceCompositionCache();
        var openForms = Board();
        var sut = BoardSut(openForms, compositions);
        var board = DocumentUri.From(Document("Board.xaml"));

        await sut.PrepareAsync(Document("Board.rdform"), new Position(6, 29), CancellationToken.None);
        openForms.Opened(board, WithTextBox("Title"), 4);
        await sut.PrepareAsync(Document("Board.rdform"), new Position(6, 29), CancellationToken.None);
        openForms.Closed(board);
        await sut.PrepareAsync(Document("Board.rdform"), new Position(6, 29), CancellationToken.None);

        Assert.AreEqual(2, compositions.Composed);
    }

    // a form designer sends the text it draws, before or after the client opens it: it is read for that request alone.
    [TestMethod]
    public async Task ATextSentWithARequest_IsNotWhatTheNextRequestReads()
    {
        var compositions = new WorkspaceCompositionCache();
        var openForms = Board();
        var sut = BoardSut(openForms, compositions, new KeptProjects(_documents, _parsing, openForms, OneProject.Registry(), compositions));
        async Task<RenameWorkspace.ProjectPart> PartAsync(SentForm? sent = null)
            => (await sut.ComposeAsync(CancellationToken.None, sent))!.DocumentOf(Document("Board.rdform"))!.Value.Part;
        bool HasTitle(RenameWorkspace.ProjectPart part) => part.Modules[0].Parse.Designer!.DesignerText!.Contains("Title", StringComparison.Ordinal);
        var before = await PartAsync();

        var sent = await PartAsync(new SentForm(DocumentUri.From(Document("Board.xaml")).GetFileSystemPath(), WithTextBox("Title")));

        Assert.IsTrue(HasTitle(sent));
        Assert.IsFalse(HasTitle(before));
        Assert.AreSame(before, await PartAsync());
    }
}
