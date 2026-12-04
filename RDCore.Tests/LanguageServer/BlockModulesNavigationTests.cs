using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Completion;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.MoveMember;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Commands;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A file of blocks is several modules: what the server answers at a position is of the module there, a block's or the file's own, and what it answers of
/// the whole document is of every module of it.
/// </summary>
[TestClass]
public sealed class BlockModulesNavigationTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-block-navigation-ws");

    // the file's own module (lines 0 to 3), a class block (4 to 9) and a module block (10 to 14).
    private const string Backup = "Attribute VB_Name = \"Backup\"\r\n"
        + "Public Sub Run()\r\n"
        + "    Debug.Print Helpers.Twice\r\n"
        + "End Sub\r\n"
        + "Class Account\r\n"
        + "Public Balance As Long\r\n"
        + "Public Sub Deposit()\r\n"
        + "    Balance = Balance + 1\r\n"
        + "End Sub\r\n"
        + "End Class\r\n"
        + "Module Helpers\r\n"
        + "Public Function Twice() As Long\r\n"
        + "    Twice = 2\r\n"
        + "End Function\r\n"
        + "End Module\r\n";

    // the file's own module (lines 0 to 2) and a class block of two procedures, not sorted (3 to 9).
    private const string Ledger = "Attribute VB_Name = \"Ledger\"\r\n"
        + "Public Sub Start()\r\n"
        + "End Sub\r\n"
        + "Class Entry\r\n"
        + "Public Sub Post()\r\n"
        + "End Sub\r\n"
        + "\r\n"
        + "Public Sub Clear()\r\n"
        + "End Sub\r\n"
        + "End Class\r\n";

    private const string LedgerSorted = "Attribute VB_Name = \"Ledger\"\r\n"
        + "Public Sub Start()\r\n"
        + "End Sub\r\n"
        + "Class Entry\r\n"
        + "Public Sub Clear()\r\n"
        + "End Sub\r\n"
        + "\r\n"
        + "Public Sub Post()\r\n"
        + "End Sub\r\n"
        + "End Class\r\n";

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    // a workspace that allows blocks in a module file.
    private readonly IOptions<SdkAppOptions> _options
        = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba", FileLevelStatements = true } });

    public BlockModulesNavigationTests()
    {
        WorkspaceDocument[] documents = [new("Backup.bas", Root, Backup, version: 4), new("Ledger.bas", Root, Ledger, version: 2)];
        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns(documents);
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        var parser = new ModuleParser(workspaceOptions: Options.Create(_options.Value.Workspace));
        foreach (var document in documents)
        {
            var uri = document.Id.Uri.ToUri();
            var parse = parser.Parse(uri, ParsingClientService.ModuleSourceOf(document));
            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
            _parsing.TryGetCached(uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = parse; return true; });
        }

        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(parser.Parse(call.Arg<Uri>(), call.Arg<string>())));
    }

    private static readonly Uri Document = DocumentUri.From(Path.Combine(Root, "Backup.bas")).ToUri();

    private static readonly Uri LedgerDocument = DocumentUri.From(Path.Combine(Root, "Ledger.bas")).ToUri();

    private static IReferencedLibraryService Libraries(ILibrarySource source)
    {
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(source, [], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        return libraries;
    }

    private RenameService Rename()
    {
        var libraries = Libraries(new InMemoryLibrarySource());
        var projects = OneProject.Registry();
        return new(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, _options, projects), libraries, _options,
            NullLogger<RenameService>.Instance, projects);
    }

    private async Task<RenameWorkspace> ComposedAsync() => (await Rename().ComposeAsync(CancellationToken.None))!;

    [TestMethod]
    [DataRow(7, 16, 5, DisplayName = "a block's own field, from its procedure")]
    [DataRow(2, 26, 11, DisplayName = "a block's function, from the file's own module")]
    public async Task ANameInADocumentOfBlocks_IsDefinedInTheModuleThatDeclaresIt(int line, int character, int declaredOn)
    {
        var definitions = (await ComposedAsync()).Definitions(Document, new Position(line, character));

        Assert.AreEqual(Document.AbsoluteUri, definitions.Single().TargetUri.ToUri().AbsoluteUri);
        Assert.AreEqual(declaredOn, definitions.Single().TargetSelectionRange.Start.Line);
    }

    [TestMethod]
    public async Task AHoverInABlock_SaysWhatTheNameIs_InTheBlocksModule()
    {
        var hovered = (await ComposedAsync()).SymbolAt(Document, new Position(7, 16));

        Assert.AreEqual("Balance", hovered?.Symbol.Name);
        Assert.AreEqual(new Range(7, 14, 7, 21), hovered?.Range);
    }

    // a symbol of one module that another module of the document names is highlighted in both.
    [TestMethod]
    public async Task TheHighlightsOfAName_AreInEveryModuleOfTheDocument()
    {
        var highlights = (await ComposedAsync()).Highlights(Document, new Position(2, 26));

        CollectionAssert.AreEquivalent(new[] { new Range(2, 24, 2, 29), new Range(11, 16, 11, 21), new Range(12, 4, 12, 9) },
            highlights.Select(highlight => highlight.Range).ToArray());
    }

    [TestMethod]
    public async Task TheLensesOfADocument_AreOfTheMembersOfEachOfItsModules()
    {
        var lenses = (await ComposedAsync()).Lenses(Document);

        CollectionAssert.IsSubsetOf(new[] { 1, 6, 11 }, lenses.Select(lens => lens.Range.Start.Line).Distinct().ToArray());
    }

    // a rename that edits two modules of one document is one edit of the document, at its version: two would be a hazard to the client.
    [TestMethod]
    [DataRow(2, 26, DisplayName = "from the file's own module")]
    [DataRow(11, 18, DisplayName = "from the block that declares it")]
    public async Task ARenameAcrossTheModulesOfADocument_IsOneEditOfIt(int line, int character)
    {
        var answer = await Rename().RenameAsync(Document, new Position(line, character), "Thrice", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var edit = answer.Value.DocumentChanges!.Single().TextDocumentEdit!;
        Assert.AreEqual(4, edit.TextDocument.Version);
        CollectionAssert.AreEquivalent(new[] { new Range(2, 24, 2, 29), new Range(11, 16, 11, 21), new Range(12, 4, 12, 9) },
            edit.Edits.Select(each => each.Range).ToArray());
    }

    // a block's module is named in the block's header: its rename edits that name and the names of it, and never the file's VB_Name nor the file, which
    // name the file's own module.
    [TestMethod]
    [DataRow(2, 18, DisplayName = "where the file's own module names it")]
    [DataRow(10, 9, DisplayName = "at the block's header")]
    public async Task ABlocksModule_IsRenamedInItsHeader_AndNeitherTheVbNameNorTheFileIs(int line, int character)
    {
        var answer = await Rename().RenameAsync(Document, new Position(line, character), "Doubles", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.ToList();
        Assert.IsFalse(changes.Any(change => change.IsRenameFile), "the file keeps its name");
        var edits = changes.Single().TextDocumentEdit!.Edits.ToList();
        CollectionAssert.AreEquivalent(new[] { new Range(2, 16, 2, 23), new Range(10, 7, 10, 14) }, edits.Select(edit => edit.Range).ToArray());
        Assert.IsTrue(edits.All(edit => edit.NewText == "Doubles"));
    }

    // the twin of the test above: the file's own module is renamed as in a file of no blocks, its VB_Name and the file both.
    [TestMethod]
    public async Task TheFilesOwnModule_IsRenamed_ItsVbNameAndItsFile()
    {
        var answer = await Rename().RenameAsync(Document, new Position(0, 23), "Archive", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        var changes = answer.Value.DocumentChanges!.ToList();
        CollectionAssert.Contains(changes.Single(change => change.IsTextDocumentEdit).TextDocumentEdit!.Edits.Select(edit => edit.Range).ToArray(),
            new Range(0, 21, 0, 27));
        Assert.AreEqual(DocumentUri.From(Path.Combine(Root, "Archive.bas")).ToUri().AbsoluteUri,
            changes.Single(change => change.IsRenameFile).RenameFile!.NewUri.ToUri().AbsoluteUri);
    }

    // a procedure of a block moves among the procedures of the block's module, and the move is verified in the block of the moved text.
    [TestMethod]
    public async Task AProcedureOfABlock_MovesAmongTheProceduresOfItsBlock()
    {
        var answer = await new MoveMemberService(Rename(), _parsing)
            .MoveAsync(LedgerDocument, new SourceRange(7, 12, 7, 12), MemberMoveDirection.Up, CancellationToken.None);

        // the lines the move leaves, blank lines aside: which blank lines a move leaves is MemberEdits' rule, and its tests' to pin.
        static string[] Written(string text) => [.. text.Split("\r\n").Where(line => line.Length > 0)];
        Assert.IsNotNull(answer.Edits, answer.Refusal);
        CollectionAssert.AreEqual(Written(LedgerSorted), Written(DeclarationEdits.ApplyTo(Ledger, answer.Edits)));
    }

    // each module of a document is sorted on its own: the file's own procedures are sorted already, the block's are not.
    [TestMethod]
    public async Task TheSortOfADocument_SortsTheProceduresOfEachOfItsModules()
    {
        var sut = new MoveMemberService(Rename(), _parsing);

        var offered = await sut.SortOfferAsync(LedgerDocument, CancellationToken.None);
        var answer = await sut.SortAsync(LedgerDocument, CancellationToken.None);

        Assert.IsNotNull(offered, "the block's procedures are not sorted");
        Assert.IsNotNull(answer.Edits, answer.Refusal);
        Assert.AreEqual(LedgerSorted, DeclarationEdits.ApplyTo(Ledger, answer.Edits));
    }

    private async Task<string[]> CompletedAtAsync(int line, int character)
    {
        var source = new InMemoryLibrarySource();
        var libraries = Libraries(source);
        var sut = new CompletionService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, _options), libraries, source,
            new ClientVerbRegistry(), _options,
            NullLogger<CompletionService>.Instance, OneProject.Registry());
        return [.. (await sut.CompleteDocumentAsync(Document, new Position(line, character), CancellationToken.None)).Items.Select(item => item.Label)];
    }

    // a line of a class block is completed in that class: its fields are names there, and RaiseEvent, which only a class writes, is offered.
    [TestMethod]
    public async Task ALineOfAClassBlock_IsCompletedInThatClass()
    {
        var labels = await CompletedAtAsync(7, 4);

        CollectionAssert.Contains(labels, "Balance");
        CollectionAssert.Contains(labels, "RaiseEvent");
    }

    [TestMethod]
    public async Task ALineOfTheFilesOwnModule_IsCompletedInIt_WithTheBlocksModulesAmongItsNames()
    {
        var labels = await CompletedAtAsync(2, 4);

        CollectionAssert.Contains(labels, "Helpers");
        CollectionAssert.DoesNotContain(labels, "Balance");
        CollectionAssert.DoesNotContain(labels, "RaiseEvent");
    }
}
