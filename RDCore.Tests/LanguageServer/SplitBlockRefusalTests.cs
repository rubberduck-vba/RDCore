using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using System.Globalization;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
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

    private const string Split = "Attribute VB_Name = \"SplitMod\"\r\nPublic Counter As Long\r\nPublic Sub Main()\r\n    Dim a As Long\r\n    a = 1\r\n"
        + "    Other 1, 2\r\n#If C Then\r\n    If a = 1 Then\r\n#Else\r\n    If a = 2 Then\r\n#End If\r\n        a = 3\r\n    End If\r\nEnd Sub\r\n"
        + "Public Sub Twin(ByVal m As Long)\r\n    Dim y As Long\r\n    y = m * 2\r\n    Debug.Print y\r\nEnd Sub\r\n";

    private const string Plain
        = "Attribute VB_Name = \"PlainMod\"\r\nPublic Sub Other(ByVal p As Long, ByVal q As Long)\r\n    Dim zzz As Long\r\n    zzz = 1\r\nEnd Sub\r\n"
        + "Public Sub Run(ByVal n As Long)\r\n    Dim x As Long\r\n    x = n * 2\r\n    Debug.Print x\r\nEnd Sub\r\n";

    private const string Writes
        = "Attribute VB_Name = \"WritesMod\"\r\nPublic Sub Third(ByVal x As Long, ByVal y As Long)\r\n    Dim a As Long\r\n    a = 1\r\n"
        + "    Counter = 2\r\nEnd Sub\r\n";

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
        var dead = RDCore.Tests.Symbols.TestDeadBranches.HoldingLine(first, Split, "If a = 1 Then");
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
        var answer = await Rename().RenameAsync(SplitDocument, new Position(3, 8), "b", CancellationToken.None);

        Assert.IsNull(answer.Value);
        Assert.AreEqual(Refusal("a"), answer.Refusal);
    }

    [TestMethod]
    public async Task APrepare_OnASplitModule_IsRefused()
    {
        var answer = await Rename().PrepareAsync(SplitDocument, new Position(3, 8), CancellationToken.None);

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

        Assert.IsEmpty(composed.LinkedEditing(SplitDocument, new Position(3, 8)).Ranges!.ToList());
        Assert.IsNotEmpty(composed.LinkedEditing(WritesDocument, new Position(2, 8)).Ranges!.ToList());
    }

    // navigation reads the module as written, as it always did: the declaration of the name is found.
    [TestMethod]
    public async Task NavigationOnASplitModule_StillAnswers()
    {
        var composed = (await Rename().ComposeAsync(CancellationToken.None))!;

        Assert.IsNotEmpty(composed.Definitions(SplitDocument, new Position(4, 4)).ToList());
    }

    // arm 1, the choke point every refactoring finds its module by: the request is refused with the SDK's message; a module that is not split is found.
    [TestMethod]
    public async Task ARefactoringsModule_IfSplit_IsRefusedWhereItIsFound_WithTheOneMessage()
    {
        var composed = (await Rename().ComposeAsync(CancellationToken.None))!;

        var refused = Assert.ThrowsExactly<RpcErrorException>(() => composed.DocumentAt(SplitDocument, new Position(3, 8)));

        Assert.AreEqual(Refusal("SplitMod"), refused.Message);
        Assert.IsNotNull(composed.DocumentAt(PlainDocument, new Position(2, 8)));
    }

    [TestMethod]
    public void TheOneMessage_IsTheSDKs_InEnglishAndFrench()
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("en");
            var english = RefactoringTitles.RenameRefusal(RenameRefusalKind.SplitBlock, "a");
            CultureInfo.CurrentUICulture = new CultureInfo("fr");
            var french = RefactoringTitles.RenameRefusal(RenameRefusalKind.SplitBlock, "a");

            Assert.Contains("#If", english);
            Assert.Contains("branche #If", french);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    // a non-rename refactoring on the split module (Sort Members): refused at the same choke, with the same message, and still served for a plain one.
    [TestMethod]
    public async Task SortMembers_OfASplitModule_IsRefused_AndOfAPlainOneIsNot()
    {
        var sut = new MoveMemberService(Rename(), _parsing);

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => sut.SortOfferAsync(SplitDocument, CancellationToken.None));

        Assert.AreEqual(Refusal("SplitMod"), refused.Message);
        _ = await sut.SortOfferAsync(PlainDocument, CancellationToken.None);
    }

    // arm 2, through a refactoring that is no rename: a procedure a split module calls, on a line the editor may read wrongly, is not reordered.
    [TestMethod]
    public async Task ReorderingParameters_OfAProcedureASplitModuleWrites_IsRefusedWithTheMessage_AndOfAnotherIsNot()
    {
        var sut = new ParameterReorderService(Rename());

        var written = await sut.OfferAsync(PlainDocument, new SourcePosition(1, 12), CancellationToken.None);
        var unwritten = await sut.OfferAsync(WritesDocument, new SourcePosition(1, 12), CancellationToken.None);

        Assert.AreEqual(Refusal("Other"), written!.Value.Refusal);
        Assert.IsNull(unwritten!.Value.Refusal);
    }

    // arm 3: a module the refactoring edits is split, whichever module it is asked at.
    [TestMethod]
    public async Task AModuleTheEditWritesIn_IfSplit_IsRefused_WhateverTheNameIs()
    {
        var composed = (await Rename().ComposeAsync(CancellationToken.None))!;
        var (part, plain) = composed.DocumentOf(PlainDocument)!.Value;
        var (_, split) = composed.DocumentOf(SplitDocument)!.Value;

        Assert.AreEqual(Refusal("zzz"), RenameWorkspace.SplitMessageOf(part, plain, "zzz", [split]));
        Assert.IsNull(RenameWorkspace.SplitMessageOf(part, plain, "zzz", [plain]));
    }

    private static RefactorAnswer Answer(string id, string value) => new() { Id = id, Value = value };

    // arm 3 and the others, for the refactorings that find more modules than the one they are asked at (SplitRefusal): Inline Member edits each call's module.
    [TestMethod]
    public async Task InliningAProcedure_ASplitModuleCalls_IsRefusedWithTheMessage()
    {
        var sut = new InlineMemberService(Rename(), _parsing, _options);

        var answer = await sut.ApplyAsync(PlainDocument, new SourcePosition(1, 12), [], [], CancellationToken.None);

        Assert.IsNull(answer.Edit);
        Assert.AreEqual(Refusal("Other"), answer.Refusal);
    }

    // Extract Method replaces the duplicates the user ticks, in whichever module they are.
    [TestMethod]
    public async Task ExtractingAMethod_WhoseDuplicateIsInASplitModule_IsRefusedWithTheMessage_WhenItIsReplaced()
    {
        var sut = new ExtractMethodService(Rename(), _parsing, _options);
        var selection = new SourceRange(7, 0, 9, 0);
        var items = (await sut.PrepareAsync(PlainDocument, selection, CancellationToken.None)).Choices
            .Single(choice => choice.Id == ExtractMethodService.DuplicatesChoice).Items;
        RefactorAnswer[] answers =
        [
            Answer(ExtractMethodService.NameChoice, "Doubled"),
            Answer(ExtractMethodService.AccessibilityChoice, "Public"),
            new RefactorAnswer
            {
                Id = ExtractMethodService.DuplicatesChoice,
                Items = [new RefactorItemAnswer { Id = items.Single().Id, Answers = [Answer(ExtractMethodService.DuplicateReplaceChoice, "true")] }],
            },
        ];

        var answer = await sut.ApplyAsync(PlainDocument, selection, answers, [], CancellationToken.None);

        Assert.IsNull(answer.Edit);
        Assert.AreEqual(Refusal("Doubled"), answer.Refusal);
    }

    // Encapsulate Field, asked at a use of a field that a split module declares: the field's module is not the one the cursor is in. Prepared, it is a refusal
    // notice with its own code, and applied, the message: neither fails the request.
    [TestMethod]
    public async Task EncapsulatingAFieldASplitModuleDeclares_FromAUseInAnotherModule_IsRefusedWithTheMessage()
    {
        var sut = new EncapsulateFieldService(Rename(), _parsing, _options);

        var prepared = await sut.PrepareAsync(WritesDocument, new SourcePosition(4, 6), CancellationToken.None);
        var applied = await sut.ApplyAsync(WritesDocument, new SourcePosition(4, 6), [], [], CancellationToken.None);

        var notice = prepared.Notices.Single();
        Assert.AreEqual(EncapsulateFieldService.SplitBlockCode, notice.Code);
        Assert.AreEqual(RefactorNoticeKind.Refusal, notice.Kind);
        Assert.AreEqual(Refusal("Counter"), notice.Message);
        Assert.IsNull(applied.Edit);
        Assert.AreEqual(Refusal("Counter"), applied.Refusal);
    }

    // the word test is lexical and whole: a name that is only inside other words of a split module does not refuse.
    [TestMethod]
    public async Task AShortName_ThatIsOnlyInsideOtherWordsOfASplitModule_RefusesNothing()
    {
        var composed = (await Rename().ComposeAsync(CancellationToken.None))!;
        var (part, plain) = composed.DocumentOf(PlainDocument)!.Value;

        Assert.IsNull(RenameWorkspace.SplitMessageOf(part, plain, "i"));
    }
}
