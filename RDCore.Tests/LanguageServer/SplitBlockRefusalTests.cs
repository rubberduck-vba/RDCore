using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A module whose blocks a <c>#If</c> branch splits is read from its live lines by the program and as written by the editor (<strong>MS-VBAL §3.4</strong>):
/// an edit made from the editor's reading could miss an occurrence, so a rename and the refactorings of such a module are refused, by one predicate, with one
/// message. What only reads still answers.
/// </summary>
[TestClass]
public sealed class SplitBlockRefusalTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-split-block-ws");

    private const string Split = "Attribute VB_Name = \"SplitMod\"\r\nPublic Sub Main()\r\n    Dim a As Long\r\n    a = 1\r\n#If C Then\r\n"
        + "    If a = 1 Then\r\n#Else\r\n"
        + "    If a = 2 Then\r\n#End If\r\n        a = 3\r\n    End If\r\nEnd Sub\r\n";

    private const string Plain = "Attribute VB_Name = \"PlainMod\"\r\nPublic Sub Other()\r\n    Dim zzz As Long\r\n    zzz = 1\r\nEnd Sub\r\n";

    private const string Writes = "Attribute VB_Name = \"WritesMod\"\r\nPublic Sub Third()\r\n    Dim a As Long\r\n    a = 1\r\nEnd Sub\r\n";

    private static readonly Uri SplitDocument = DocumentUri.From(Path.Combine(Root, "SplitMod.bas")).ToUri();

    private static readonly Uri PlainDocument = DocumentUri.From(Path.Combine(Root, "PlainMod.bas")).ToUri();

    private static readonly Uri WritesDocument = DocumentUri.From(Path.Combine(Root, "WritesMod.bas")).ToUri();

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IOptions<SdkAppOptions> _options
        = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });

    public SplitBlockRefusalTests() => Hold(Plain, Writes);

    // the documents the workspace holds: the split one, whose chosen parse is of its live lines, and the others as the parser reads them.
    private void Hold(params string[] others)
    {
        var parser = new ModuleParser();
        var first = parser.Parse(SplitDocument, Split);
        var dead = first.PrecompilerTrivia.SelectMany(root => new[] { root }.Concat(root.Descendants())).OfType<PrecompilerTriviaNode>()
            .Where(body => body.Source.Contains("If a = 1 Then", StringComparison.Ordinal)).Take(1).Select(body => body.SourceLocation).ToArray();
        var chosen = LiveParse.Of(first, Split, [.. dead], text => parser.Parse(SplitDocument, text));
        Assert.IsNotNull(chosen.First, "the module is read from its live lines");

        var held = new List<(string Name, Uri Uri, string Text, ModuleParseResult Parse)> { ("SplitMod.bas", SplitDocument, Split, chosen) };
        held.AddRange(others.Zip([PlainDocument, WritesDocument]).Select(pair => (Path.GetFileName(pair.Second.AbsolutePath), pair.Second, pair.First,
            parser.Parse(pair.Second, pair.First))));
        var documents = held.Select(each => new WorkspaceDocument(each.Name, Root, each.Text, version: 1)).ToArray();
        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns(documents);
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var (each, document) in held.Zip(documents))
        {
            _documents.TryGetDocument(each.Uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(each.Uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(each.Parse));
            _parsing.TryGetCached(each.Uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = each.Parse; return true; });
        }

        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(parser.Parse(call.Arg<Uri>(), call.Arg<string>())));
    }

    private RenameService Rename()
    {
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(
                call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        var projects = OneProject.Registry();
        return new(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, _options, projects), libraries, _options,
            NullLogger<RenameService>.Instance, projects);
    }

    private static string Refusal(string name) => RefactoringTitles.RenameRefusal(RenameRefusalKind.SplitBlock, name);

    // the position of the name `a` declared on line 2, and `zzz` on line 2 of the others.
    [TestMethod]
    public async Task ARename_OnASplitModule_IsRefused_WithTheOneMessage()
    {
        var answer = await Rename().RenameAsync(SplitDocument, new Position(2, 8), "b", CancellationToken.None);

        Assert.IsNull(answer.Value);
        Assert.AreEqual(Refusal("a"), answer.Refusal);
    }

    [TestMethod]
    public async Task APrepare_OnASplitModule_IsRefused()
    {
        var answer = await Rename().PrepareAsync(SplitDocument, new Position(2, 8), CancellationToken.None);

        Assert.IsNull(answer.Value);
        Assert.AreEqual(Refusal("a"), answer.Refusal);
    }

    [TestMethod]
    public async Task ARename_OfANameASplitModuleDoesNotWrite_IsAllowed_InAnotherModule()
    {
        var answer = await Rename().RenameAsync(PlainDocument, new Position(2, 8), "total", CancellationToken.None);

        Assert.IsNotNull(answer.Value, answer.Refusal);
    }

    [TestMethod]
    public async Task ARename_OfANameASplitModuleWrites_IsRefused_EvenInAnotherModule()
    {
        var answer = await Rename().RenameAsync(WritesDocument, new Position(2, 8), "b", CancellationToken.None);

        Assert.IsNull(answer.Value);
        Assert.AreEqual(Refusal("a"), answer.Refusal);
    }

    [TestMethod]
    public async Task ALinkedEditing_OnASplitModule_AnswersNoRange()
    {
        var composed = (await Rename().ComposeAsync(CancellationToken.None))!;

        Assert.IsEmpty(composed.LinkedEditing(SplitDocument, new Position(2, 8)).Ranges!.ToList());
        Assert.IsNotEmpty(composed.LinkedEditing(WritesDocument, new Position(2, 8)).Ranges!.ToList());
    }

    // navigation reads the module as written, as it always did: the declaration of the name is found.
    [TestMethod]
    public async Task NavigationOnASplitModule_StillAnswers()
    {
        var composed = (await Rename().ComposeAsync(CancellationToken.None))!;

        Assert.IsNotEmpty(composed.Definitions(SplitDocument, new Position(3, 4)).ToList());
    }

    [TestMethod]
    public async Task ARefactoringOfASplitModule_IsOfferedNoPlace()
    {
        var composed = (await Rename().ComposeAsync(CancellationToken.None))!;

        Assert.IsNull(composed.RefactorableAt(SplitDocument, new Position(2, 8)));
        Assert.IsNotNull(composed.RefactorableAt(PlainDocument, new Position(2, 8)));
    }
}
