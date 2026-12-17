using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Analyzers;
using RDCore.LanguageServer.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.MoveMember;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// Move Member Up and Move Member Down as a client asks them of a range of a document: which moves are offered, the module each leaves, and the code actions
/// that offer them.
/// </summary>
[TestClass]
public sealed class MoveMemberServiceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-movemember-ws");

    // First has a comment above it; the Property Get and Let of Value move together; Second and Third are in a branch of an #If block, which Last is not in.
    private const string Module =
        "Option Explicit\r\n" +
        "Private count As Long\r\n" +
        "\r\n" +
        "' runs first\r\n" +
        "Public Sub First()\r\n" +
        "    count = 1\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Property Get Value() As Long\r\n" +
        "    Value = count\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Let Value(ByVal v As Long)\r\n" +
        "    count = v\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "#If VBA7 Then\r\n" +
        "Public Sub Second()\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Sub Third()\r\n" +
        "End Sub\r\n" +
        "#End If\r\n" +
        "\r\n" +
        "Public Sub Last()\r\n" +
        "End Sub\r\n";

    private const string Declarations = "Option Explicit\r\nPrivate count As Long\r\n\r\n";
    private const string FirstText = "' runs first\r\nPublic Sub First()\r\n    count = 1\r\nEnd Sub\r\n";
    private const string ValueText = "Public Property Get Value() As Long\r\n    Value = count\r\nEnd Property\r\n\r\n" +
        "Public Property Let Value(ByVal v As Long)\r\n    count = v\r\nEnd Property\r\n";
    private const string BlockAndLast = "#If VBA7 Then\r\nPublic Sub Second()\r\nEnd Sub\r\n\r\nPublic Sub Third()\r\nEnd Sub\r\n#End If\r\n\r\nPublic Sub Last()\r\nEnd Sub\r\n";

    // the property comes before the function; a comment of its own is between the function and the Subs, which are not in the order of their names.
    private const string Unsorted =
        "Option Explicit\r\n" +
        "\r\n" +
        "Public Property Get Name() As String\r\n" +
        "    Name = \"x\"\r\n" +
        "End Property\r\n" +
        "Public Property Let Name(ByVal v As String)\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Function Twice(ByVal n As Long) As Long\r\n" +
        "    Twice = n * 2\r\n" +
        "End Function\r\n" +
        "\r\n" +
        "' a comment of its own\r\n" +
        "\r\n" +
        "Public Sub Zeta()\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Sub Alpha()\r\n" +
        "End Sub\r\n";

    private const string Sorted =
        "Option Explicit\r\n" +
        "\r\n" +
        "Public Function Twice(ByVal n As Long) As Long\r\n" +
        "    Twice = n * 2\r\n" +
        "End Function\r\n" +
        "\r\n" +
        "Public Property Get Name() As String\r\n" +
        "    Name = \"x\"\r\n" +
        "End Property\r\n" +
        "Public Property Let Name(ByVal v As String)\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "' a comment of its own\r\n" +
        "\r\n" +
        "Public Sub Alpha()\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Sub Zeta()\r\n" +
        "End Sub\r\n";

    // Item is written Set, Let, Get, each with a comment or a body of its own; Amount is written Get, then Let, with a Sub between them; Omega and Beta are
    // not in the order of their names.
    private const string ItemInOrder =
        "' written first\r\n" +
        "Public Property Get Item() As Long\r\n" +
        "    Item = v\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Let Item(ByVal n As Long)\r\n" +
        "    v = n\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "' written last\r\n" +
        "Public Property Set Item(ByVal o As Object)\r\n" +
        "    ' the set body\r\n" +
        "End Property\r\n";

    private const string ItemOutOfOrder =
        "' written last\r\n" +
        "Public Property Set Item(ByVal o As Object)\r\n" +
        "    ' the set body\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Let Item(ByVal n As Long)\r\n" +
        "    v = n\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "' written first\r\n" +
        "Public Property Get Item() As Long\r\n" +
        "    Item = v\r\n" +
        "End Property\r\n";

    private const string AccessorsTail =
        "\r\n" +
        "Public Property Get Amount() As Long\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Sub Beta()\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Property Let Amount(ByVal n As Long)\r\n" +
        "End Property\r\n";

    private const string Accessors =
        "Option Explicit\r\n" +
        "Private v As Long\r\n" +
        "\r\n" +
        "Public Sub Omega()\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        ItemOutOfOrder +
        AccessorsTail;

    private const int Version = 3;

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly RenameService _rename;

    public MoveMemberServiceTests()
    {
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        _documents.WorkspaceRoot.Returns(Root);
        var module = new WorkspaceDocument("Main.bas", Root, Module, version: Version);
        var unsorted = new WorkspaceDocument("Unsorted.bas", Root, Unsorted, version: Version);
        var accessors = new WorkspaceDocument("Accessors.bas", Root, Accessors, version: Version);
        _documents.GetAllDocuments().Returns([module, unsorted, accessors]);
        var accessorsUri = accessors.Id.Uri.ToUri();
        _documents.TryGetDocument(accessorsUri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = accessors; return true; });
        _parsing.ParseDocumentAsync(accessorsUri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(accessorsUri, Accessors)));
        var uri = module.Id.Uri.ToUri();
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = module; return true; });
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, Module)));
        var unsortedUri = unsorted.Id.Uri.ToUri();
        _documents.TryGetDocument(unsortedUri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = unsorted; return true; });
        _parsing.ParseDocumentAsync(unsortedUri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(unsortedUri, Unsorted)));
        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
                .ProvideSymbols()]);
        _rename = new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, options), libraries, options,
            NullLogger<RenameService>.Instance, OneProject.Registry());
    }

    private static Uri Document => DocumentUri.From(Path.Combine(Root, "Main.bas")).ToUri();

    private MoveMemberService Sut() => new(_rename, _parsing);

    private static SourceRange At(int line, int character) => new(line, character, line, character);

    private async Task<string> MovedAsync(SourceRange range, MemberMoveDirection direction)
    {
        var answer = await Sut().MoveAsync(Document, range, direction, CancellationToken.None);
        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(Version, answer.Version);
        return DeclarationEdits.ApplyTo(Module, answer.Edits!);
    }

    [TestMethod]
    public async Task AProcedureMovedDown_GoesBelowTheNextOne_WithTheCommentAboveIt()
    {
        var moved = await MovedAsync(At(5, 4), MemberMoveDirection.Down);

        Assert.AreEqual(Declarations + ValueText + "\r\n" + FirstText + "\r\n" + BlockAndLast, moved);
    }

    [TestMethod]
    [DataRow(9, 4, DisplayName = "from the Property Get")]
    [DataRow(13, 4, DisplayName = "from the Property Let")]
    public async Task APropertyMoved_TakesItsOtherHalfWithIt(int line, int character)
    {
        var moved = await MovedAsync(At(line, character), MemberMoveDirection.Up);

        Assert.AreEqual(Declarations + ValueText + "\r\n" + FirstText + "\r\n" + BlockAndLast, moved);
    }

    [TestMethod]
    public async Task AProcedureInABranch_MovesWithinIt()
    {
        var moved = await MovedAsync(At(17, 0), MemberMoveDirection.Down);

        Assert.AreEqual(
            Declarations + FirstText + "\r\n" + ValueText + "\r\n" +
            "#If VBA7 Then\r\nPublic Sub Third()\r\nEnd Sub\r\n\r\nPublic Sub Second()\r\nEnd Sub\r\n#End If\r\n\r\nPublic Sub Last()\r\nEnd Sub\r\n",
            moved);
    }

    [TestMethod]
    public async Task TheFirstProcedure_IsNotMovedIntoTheDeclarations_AndTheLastIsNotOfferedDown()
    {
        var first = await Sut().OffersAsync(Document, At(4, 0), CancellationToken.None);
        var last = await Sut().OffersAsync(Document, At(24, 0), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { MemberMoveDirection.Down }, first.Select(offer => offer.Direction).ToArray());
        Assert.AreEqual("Move 'First' down", first[0].Title);
        CollectionAssert.AreEqual(new[] { MemberMoveDirection.Up }, last.Select(offer => offer.Direction).ToArray());
    }

    [TestMethod]
    [DataRow(1, 0, 1, 0, DisplayName = "the declarations")]
    [DataRow(7, 0, 7, 0, DisplayName = "a blank line between two procedures")]
    [DataRow(5, 0, 9, 0, DisplayName = "a selection of two procedures")]
    public async Task ARangeInNoProcedure_IsOfferedNoMove(int startLine, int startCharacter, int endLine, int endCharacter)
    {
        Assert.IsEmpty(await Sut().OffersAsync(Document, new SourceRange(startLine, startCharacter, endLine, endCharacter), CancellationToken.None));
    }

    [TestMethod]
    public async Task AMoveIntoABranch_OrOutOfOne_IsRefused_WithWhy()
    {
        var second = await Sut().OffersAsync(Document, At(17, 0), CancellationToken.None);
        var third = await Sut().OffersAsync(Document, At(20, 0), CancellationToken.None);
        var last = await Sut().OffersAsync(Document, At(24, 0), CancellationToken.None);

        StringAssert.StartsWith(second.Single(offer => offer.Direction is MemberMoveDirection.Up).Refusal, "'Second' is in a branch of an #If block that 'Value' is not in");
        Assert.IsNull(second.Single(offer => offer.Direction is MemberMoveDirection.Down).Refusal);
        StringAssert.StartsWith(third.Single(offer => offer.Direction is MemberMoveDirection.Down).Refusal, "'Third' is in a branch of an #If block that 'Last' is not in");
        StringAssert.StartsWith(last.Single().Refusal, "'Third' is in a branch of an #If block that 'Last' is not in: moved past it, 'Last' would go into the branch");

        var refused = await Sut().MoveAsync(Document, At(24, 0), MemberMoveDirection.Up, CancellationToken.None);
        Assert.IsNull(refused.Edits);
        Assert.AreEqual(last.Single().Refusal, refused.Refusal);
    }

    [TestMethod]
    public void TheVerification_TakesOnlyTheModuleAsTheMoveLeavesIt()
    {
        var parse = new ModuleParser().Parse(Document, Module);
        var plan = MemberMoves.Plan(parse, Module, At(5, 4), MemberMoveDirection.Down)!;
        var moved = DeclarationEdits.ApplyTo(Module, MemberMoves.Edits(parse, Module, plan));
        var intoTheBlock = Declarations + ValueText + "\r\n#If VBA7 Then\r\n" + FirstText + "\r\nPublic Sub Second()\r\nEnd Sub\r\n\r\nPublic Sub Third()\r\nEnd Sub\r\n#End If\r\n\r\nPublic Sub Last()\r\nEnd Sub\r\n";

        Assert.IsTrue(MemberMoves.Verify(plan, new ModuleParser().Parse(Document, moved)));
        Assert.IsFalse(MemberMoves.Verify(plan, parse), "not moved");
        Assert.IsFalse(MemberMoves.Verify(plan, new ModuleParser().Parse(Document, intoTheBlock)), "moved into a branch");
        Assert.IsFalse(MemberMoves.Verify(plan, new ModuleParser().Parse(Document, moved.Replace("End Sub\r\n\r\n#If", "End Sub\r\n\r\n#If (", StringComparison.Ordinal))), "does not parse");
    }

    [TestMethod]
    public async Task AClientWithNoDialog_IsSentTheMoveWithItsEdit()
    {
        var actions = await ActionsAsync(new Range(5, 4, 5, 4));

        var action = actions.Single();
        Assert.AreEqual(CodeActionHandler.RefactorMoveMemberDown, action.Kind);
        Assert.AreEqual("Move 'First' down", action.Title);
        var edits = action.Edit!.DocumentChanges?.Single().TextDocumentEdit!.Edits ?? action.Edit.Changes![DocumentUri.From(Document)];
        Assert.HasCount(2, edits);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "a client that shows an action it cannot take")]
    [DataRow(false, DisplayName = "a client that does not")]
    public async Task ARefusedMove_IsOfferedDisabled_WithWhy_ToAClientThatShowsSo(bool showsDisabled)
    {
        var actions = await ActionsAsync(new Range(17, 0, 17, 0), showsDisabled: showsDisabled);

        Assert.IsNotNull(actions.SingleOrDefault(action => action.Kind == CodeActionHandler.RefactorMoveMemberDown)?.Edit);
        var up = actions.SingleOrDefault(action => action.Kind == CodeActionHandler.RefactorMoveMemberUp);
        if (!showsDisabled)
        {
            Assert.IsNull(up);
            return;
        }

        Assert.IsNull(up!.Edit);
        StringAssert.StartsWith(up.Disabled!.Reason, "'Second' is in a branch of an #If block");
    }

    [TestMethod]
    public async Task AClientThatResolvesEdits_IsSentTheMoveWithoutItsEdit_AndResolvesIt()
    {
        var handler = Handler(resolvesEdits: true);
        var action = (await ActionsAsync(handler, new Range(5, 4, 5, 4))).Single();
        Assert.IsNull(action.Edit);

        var resolved = await handler.Handle(action, CancellationToken.None);

        var edits = resolved.Edit!.DocumentChanges?.Single().TextDocumentEdit!.Edits ?? resolved.Edit.Changes![DocumentUri.From(Document)];
        Assert.HasCount(2, edits);
    }

    [TestMethod]
    public async Task AMoveResolvedAfterItsDocumentChanged_IsRefused()
    {
        var handler = Handler(resolvesEdits: true);
        var action = (await ActionsAsync(handler, new Range(5, 4, 5, 4))).Single();
        ((JObject)action.Data!)["version"] = Version - 1;

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => handler.Handle(action, CancellationToken.None));

        Assert.AreEqual(MoveMemberService.DocumentChanged(RefactoringKinds.MoveMemberDown), refused.Message);
    }

    private CodeActionHandler Handler(bool showsDisabled = false, bool resolvesEdits = false)
    {
        var handler = new CodeActionHandler(_rename, _documents, new System.IO.Abstractions.TestingHelpers.MockFileSystem(), new ExtractMethodService(_rename, _parsing,
            Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } }),
            NoEditorDiagnostics.Service()), Sut(),
            Substitute.For<IPlatformClientCapabilitiesService>(), new OmniSharp.Extensions.LanguageServer.Protocol.Serialization.LspSerializer());
        ((IRegistration<CodeActionRegistrationOptions, CodeActionCapability>)handler).GetRegistrationOptions(new(), new ClientCapabilities
        {
            TextDocument = new()
            {
                CodeAction = new CodeActionCapability
                {
                    DisabledSupport = showsDisabled,
                    DataSupport = resolvesEdits,
                    ResolveSupport = resolvesEdits ? new CodeActionCapabilityResolveSupportOptions { Properties = new Container<string>("edit") } : null,
                },
            },
        });
        return handler;
    }

    private Task<IReadOnlyList<CodeAction>> ActionsAsync(Range range, bool showsDisabled = false) => ActionsAsync(Handler(showsDisabled), range);

    // the moves a client is offered for a range, among the code actions of the document; the source actions, when asked for those.
    private static async Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, Range range, Uri? document = null, string only = "refactor.move")
    {
        var actions = await handler.Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(DocumentUri.From(document ?? Document)),
            Range = range,
            Context = new CodeActionContext { Diagnostics = new Container<Diagnostic>(), Only = new Container<CodeActionKind>(new CodeActionKind(only)) },
        }, CancellationToken.None);
        return [.. actions!.Select(action => action.CodeAction!)];
    }

    private static Uri UnsortedDocument => DocumentUri.From(Path.Combine(Root, "Unsorted.bas")).ToUri();

    [TestMethod]
    public async Task TheProceduresOfAModule_AreSortedByKind_ThenByName_NoneOfThemPastACommentOfItsOwn()
    {
        var answer = await Sut().SortAsync(UnsortedDocument, CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(Version, answer.Version);
        Assert.AreEqual(Sorted, DeclarationEdits.ApplyTo(Unsorted, answer.Edits!));
    }

    [TestMethod]
    public async Task AModuleWhoseProceduresAreSorted_IsOfferedNoSort()
    {
        Assert.IsNull(await Sut().SortOfferAsync(Document, CancellationToken.None));
        Assert.AreEqual("Sort procedures by kind, then by name", await Sut().SortOfferAsync(UnsortedDocument, CancellationToken.None));

        var refused = await Sut().SortAsync(Document, CancellationToken.None);
        Assert.IsNull(refused.Edits);
        Assert.AreEqual("The procedures of this module are sorted already.", refused.Refusal);
    }

    [TestMethod]
    public void NoProcedureIsSortedIntoABranch_OrOutOfOne()
    {
        const string text = "Option Explicit\r\n#If VBA7 Then\r\nPublic Sub Beta()\r\nEnd Sub\r\n#End If\r\n\r\nPublic Sub Alpha()\r\nEnd Sub\r\n";

        Assert.IsEmpty(MemberMoves.Sort(new ModuleParser().Parse(Document, text), text));
    }

    [TestMethod]
    public void TheVerificationOfASort_TakesOnlyTheModuleSorted()
    {
        var unsorted = new ModuleParser().Parse(UnsortedDocument, Unsorted);

        Assert.IsTrue(MemberMoves.VerifySort(unsorted, new ModuleParser().Parse(UnsortedDocument, Sorted), Sorted));
        Assert.IsFalse(MemberMoves.VerifySort(unsorted, unsorted, Unsorted), "not sorted");
        var lost = Sorted.Replace("Public Sub Alpha()\r\nEnd Sub\r\n\r\n", string.Empty, StringComparison.Ordinal);
        Assert.IsFalse(MemberMoves.VerifySort(unsorted, new ModuleParser().Parse(UnsortedDocument, lost), lost), "a procedure lost");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a client that does not resolve edits")]
    [DataRow(true, DisplayName = "a client that resolves them")]
    public async Task AClient_IsOfferedTheSort_AsASourceAction_WithItsEdit(bool resolvesEdits)
    {
        var handler = Handler(resolvesEdits: resolvesEdits);
        var action = (await ActionsAsync(handler, new Range(0, 0, 0, 0), UnsortedDocument, only: "source")).Single();
        Assert.AreEqual(CodeActionHandler.SourceSortMembers, action.Kind);
        Assert.AreEqual(resolvesEdits, action.Edit is null);

        var resolved = resolvesEdits ? await handler.Handle(action, CancellationToken.None) : action;

        var edits = resolved.Edit!.DocumentChanges?.Single().TextDocumentEdit!.Edits ?? resolved.Edit.Changes![DocumentUri.From(UnsortedDocument)];
        Assert.HasCount(2, edits);
    }

    private static Uri AccessorsDocument => DocumentUri.From(Path.Combine(Root, "Accessors.bas")).ToUri();

    // the properties whose accessors the hint reports, in a module's text.
    private static string[] Hinted(string text)
        => [.. new PropertyAccessorOrderAnalyzer()
            .Analyze(new ModuleAnalysisContext(AccessorsDocument, new ModuleParser().Parse(AccessorsDocument, text), null)).Select(finding => finding.Message)];

    // the module once the accessor the hint is first at is moved up, verified as a move is; null when nothing is hinted.
    private static string? MovedUp(string text)
    {
        var parse = new ModuleParser().Parse(AccessorsDocument, text);
        var findings = new PropertyAccessorOrderAnalyzer().Analyze(new ModuleAnalysisContext(AccessorsDocument, parse, null)).ToArray();
        if (findings.Length == 0)
        {
            return null;
        }

        var plan = MemberMoves.Plan(parse, text, findings[0].Range, MemberMoveDirection.Up)!;
        Assert.IsNull(plan.Refusal);
        var moved = DeclarationEdits.ApplyTo(text, MemberMoves.Edits(parse, text, plan));
        Assert.IsTrue(MemberMoves.Verify(plan, new ModuleParser().Parse(AccessorsDocument, moved)), "the module the move leaves is the module as it should be");
        return moved;
    }

    private const string Heading = "Option Explicit\r\nPrivate v As Long\r\n\r\nPublic Sub Omega()\r\nEnd Sub\r\n\r\n";

    // Set, Let, Get: the Let goes above the Set, then the Get above the Let, each alone with its comment and its body, and the hint is gone.
    [TestMethod]
    public void AnAccessorOutOfPlace_MovesUpAlone_AboveTheFirstOneThatReadsBestAfterIt_UntilTheHintIsGone()
    {
        var first = MovedUp(Accessors)!;
        var second = MovedUp(first)!;

        const string Let = "Public Property Let Item(ByVal n As Long)\r\n    v = n\r\nEnd Property\r\n";
        const string Set = "' written last\r\nPublic Property Set Item(ByVal o As Object)\r\n    ' the set body\r\nEnd Property\r\n";
        const string Get = "' written first\r\nPublic Property Get Item() As Long\r\n    Item = v\r\nEnd Property\r\n";
        Assert.AreEqual(Heading + Let + "\r\n" + Set + "\r\n" + Get + AccessorsTail, first);
        Assert.AreEqual(Heading + ItemInOrder + AccessorsTail, second);
        Assert.IsNull(MovedUp(second));
    }

    // a comment line of its own between the accessors stays where it is: only the accessor, with the comments directly above it, moves.
    [TestMethod]
    public void AComment_BetweenTwoAccessors_StaysWhereItIs_WhenAnAccessorMovesUp()
    {
        const string Set = "Public Property Set V(ByVal o As Object)\r\nEnd Property\r\n";
        const string Get = "' reads\r\nPublic Property Get V() As Long\r\n    V = 1\r\nEnd Property\r\n";

        Assert.AreEqual(Get + "\r\n" + Set + "\r\n' a comment of its own\r\n", MovedUp(Set + "\r\n' a comment of its own\r\n\r\n" + Get));
    }

    // another member between the accessors: the accessor goes above the other one, and the member stays after it.
    [TestMethod]
    public void AnAccessor_WithAnotherMemberBetween_MovesUp_AboveTheOneThatReadsBestAfterIt_AndPassesNothingElse()
    {
        const string Set = "Public Property Set V(ByVal o As Object)\r\nEnd Property\r\n";
        const string Other = "Public Sub Other()\r\nEnd Sub\r\n";
        const string Get = "Public Property Get V() As Long\r\n    V = 1\r\nEnd Property\r\n";

        Assert.AreEqual(Get + "\r\n" + Set + "\r\n" + Other, MovedUp(Set + "\r\n" + Other + "\r\n" + Get));
    }

    // Move Member Up of an accessor that is in its place moves the whole property.
    [TestMethod]
    public void AnAccessorInItsPlace_IsMovedWithItsProperty()
    {
        var text = Heading + ItemInOrder + AccessorsTail;

        var plan = MemberMoves.Plan(new ModuleParser().Parse(AccessorsDocument, text), text, At(11, 20), MemberMoveDirection.Up)!;

        Assert.HasCount(3, plan.Units[plan.Moved].Members);
    }

    // a diagnostic that carries the fix of a move up is offered the move, for its range: as a quick fix to a client that asks for the fixes of a finding, and as the
    // refactoring to one that asks for the refactorings only; once to one that asks for everything.
    [TestMethod]
    [DataRow("quickfix", "quickfix", false, DisplayName = "asked for the fixes")]
    [DataRow(null, "quickfix", false, DisplayName = "asked for everything")]
    [DataRow("refactor.move", RefactoringKinds.MoveMemberUp, false, DisplayName = "asked for the refactorings")]
    [DataRow("quickfix", "quickfix", true, DisplayName = "asked for the fixes, edit resolved")]
    public async Task ADiagnosticWhoseFixIsAMoveUp_IsOfferedTheMove(string? only, string kind, bool resolvesEdits)
    {
        var fixes = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.MoveMemberUp } };
        var diagnostic = new Diagnostic
        {
            Code = "RDC00319", Range = new Range(11, 25, 11, 29), Severity = DiagnosticSeverity.Hint, Message = "out of order", Data = fixes.ToData(),
        };
        var handler = Handler(resolvesEdits: resolvesEdits);
        var actions = await handler.Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(DocumentUri.From(AccessorsDocument)),
            Range = diagnostic.Range,
            Context = new CodeActionContext
            {
                Diagnostics = new Container<Diagnostic>(diagnostic), Only = only is null ? null : new Container<CodeActionKind>(new CodeActionKind(only)),
            },
        }, CancellationToken.None);

        var fix = actions!.Select(action => action.CodeAction!).Single(action => action.Title == "Move 'Item' up");
        Assert.AreEqual(kind, fix.Kind.ToString());
        Assert.AreEqual(diagnostic, fix.Diagnostics!.Single());
        Assert.AreEqual(kind == "quickfix", fix.IsPreferred == true, "preferred as the fix of the finding, not as a refactoring");
        if (resolvesEdits)
        {
            Assert.IsNull(fix.Edit, "premise: the edit is made when the action is resolved");
            fix = await handler.Handle(fix, CancellationToken.None);
            Assert.AreEqual(kind, fix.Kind.ToString(), "resolving keeps the kind the action was offered under");
        }

        var edits = fix.Edit!.DocumentChanges?.Single().TextDocumentEdit!.Edits ?? fix.Edit.Changes![DocumentUri.From(AccessorsDocument)];
        Assert.HasCount(2, edits);
    }

    // a move that is refused is offered to a client that shows it so, disabled with why, as the quick fix of the finding, and never preferred.
    [TestMethod]
    public async Task ADiagnosticWhoseMoveUpIsRefused_IsOfferedDisabled_AsAQuickFix_NeverPreferred()
    {
        var fixes = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.MoveMemberUp } };
        var diagnostic = new Diagnostic
        {
            Code = "RDC00319", Range = new Range(17, 0, 17, 0), Severity = DiagnosticSeverity.Hint, Message = "out of order", Data = fixes.ToData(),
        };

        var actions = await Handler(showsDisabled: true).Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(DocumentUri.From(Document)),
            Range = diagnostic.Range,
            Context = new CodeActionContext { Diagnostics = new Container<Diagnostic>(diagnostic), Only = new Container<CodeActionKind>(CodeActionKind.QuickFix) },
        }, CancellationToken.None);

        var refused = actions!.Select(action => action.CodeAction!).Single(action => action.Title == "Move 'Second' up");
        Assert.AreEqual(CodeActionKind.QuickFix, refused.Kind);
        StringAssert.StartsWith(refused.Disabled!.Reason, "'Second' is in a branch of an #If block");
        Assert.AreNotEqual(true, refused.IsPreferred);
        Assert.AreEqual(diagnostic, refused.Diagnostics!.Single());
    }

    // sorting writes the procedures in the order of their kinds and names, and keeps the accessors of a property in the order they are written in: a module
    // that has the hint keeps it for the property it was about, and one that has none gets none.
    [TestMethod]
    public async Task SortingAModule_KeepsTheOrderOfTheAccessorsOfAProperty_AndRaisesNoNewHint()
    {
        var answer = await Sut().SortAsync(AccessorsDocument, CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        var sorted = DeclarationEdits.ApplyTo(Accessors, answer.Edits!);
        Assert.AreNotEqual(Accessors, sorted, "premise: the procedures were not sorted");
        Assert.AreEqual(1, Hinted(Accessors).Length, "premise: the property out of order has the hint");
        CollectionAssert.AreEqual(Hinted(Accessors), Hinted(sorted));
        Assert.IsLessThan(sorted.IndexOf("Property Let Amount", StringComparison.Ordinal), sorted.IndexOf("Property Get Amount", StringComparison.Ordinal));
        Assert.IsLessThan(sorted.IndexOf("Property Get Item", StringComparison.Ordinal), sorted.IndexOf("Property Set Item", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ASortResolvedAfterItsDocumentChanged_IsRefused()
    {
        var handler = Handler(resolvesEdits: true);
        var action = (await ActionsAsync(handler, new Range(0, 0, 0, 0), UnsortedDocument, only: "source")).Single();
        ((JObject)action.Data!)["version"] = Version - 1;

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => handler.Handle(action, CancellationToken.None));

        Assert.AreEqual(MoveMemberService.DocumentChanged(RefactoringKinds.SortMembers), refused.Message);
    }
}
