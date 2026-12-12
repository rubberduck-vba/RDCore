using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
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
/// Encapsulate Field offered as a code action: with its edit, or resolved; disabled with why, when it is refused or changes what the code does; nothing where
/// no field is named; a command for a client with a dialog of its own, which prepares and applies it by its kind.
/// </summary>
[TestClass]
public sealed class EncapsulateFieldCodeActionTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-encapsulatefield-actions-ws");

    private const int Version = 3;

    private const string Fields =
        "Option Explicit\r\n" +
        "Public total As Long\r\n" +
        "Public count As Long\r\n" +
        "Private hidden As Long\r\n" +
        "\r\n" +
        "Public Sub Reset()\r\n" +
        "    total = 0\r\n" +
        "End Sub\r\n";

    private const string Main =
        "Option Explicit\r\n" +
        "Private Sub Bump(ByRef n As Long)\r\n" +
        "    n = n + 1\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Sub Run()\r\n" +
        "    Bump count\r\n" +
        "    Debug.Print total\r\n" +
        "End Sub\r\n";

    private const string Texts =
        "Option Explicit\r\n" +
        "Public label As String\r\n" +
        "Public note As String\r\n" +
        "\r\n" +
        "Public Sub Retitle()\r\n" +
        "    Mid(note, 1, 1) = \"x\"\r\n" +
        "End Sub\r\n";

    private const string Stamps =
        "Option Explicit\r\n" +
        "Public Sub Stamp()\r\n" +
        "    Mid(Texts.label, 1, 1) = \"x\"\r\n" +
        "End Sub\r\n";

    // MS-VBAL §3.4: a module the program reads from its live lines, which declares a Public field, and a plain module that uses it.
    private const string SplitFields =
        "Attribute VB_Name = \"SplitFld\"\r\n" +
        "Public Counter As Long\r\n" +
        "Public Sub Main()\r\n" +
        "    Dim a As Long\r\n" +
        "#If C Then\r\n" +
        "    If a = 1 Then\r\n" +
        "#Else\r\n" +
        "    If a = 2 Then\r\n" +
        "#End If\r\n" +
        "        a = 3\r\n" +
        "    End If\r\n" +
        "End Sub\r\n";

    private const string UsesCounter =
        "Option Explicit\r\n" +
        "Public Sub Use()\r\n" +
        "    Counter = 1\r\n" +
        "End Sub\r\n";

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IPlatformClientCapabilitiesService _capabilities = Substitute.For<IPlatformClientCapabilitiesService>();
    private readonly RenameService _rename;
    private readonly IOptions<SdkAppOptions> _options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });

    public EncapsulateFieldCodeActionTests()
    {
        _documents.WorkspaceRoot.Returns(Root);
        var documents = new[]
        {
            new WorkspaceDocument("Fields.bas", Root, Fields, version: Version), new WorkspaceDocument("Main.bas", Root, Main, version: 1),
            new WorkspaceDocument("Texts.bas", Root, Texts, version: 1), new WorkspaceDocument("Stamps.bas", Root, Stamps, version: 1),
            new WorkspaceDocument("SplitFld.bas", Root, SplitFields, version: 1), new WorkspaceDocument("UsesCounter.bas", Root, UsesCounter, version: 1),
        };
        _documents.GetAllDocuments().Returns(documents);
        // the client has them open, so their edits name the version it has.
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var document in documents)
        {
            var uri = document.Id.Uri.ToUri();
            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, document.Text)));
        }

        // the program reads the module with the split block from its live lines.
        var splitUri = DocumentUri.From(Path.Combine(Root, "SplitFld.bas")).ToUri();
        var parser = new ModuleParser();
        var first = parser.Parse(splitUri, SplitFields);
        var dead = RDCore.Tests.Symbols.TestDeadBranches.HoldingLine(first, SplitFields, "If a = 1 Then");
        var chosen = LiveParse.Of(first, SplitFields, dead, text => parser.Parse(splitUri, text));
        Assert.IsNotNull(chosen.First, "the module is read from its live lines");
        _parsing.ParseDocumentAsync(splitUri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(chosen));

        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));

        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
                .ProvideSymbols()]);
        _rename = new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, _options), libraries, _options,
            NullLogger<RenameService>.Instance, OneProject.Registry());
    }

    private static DocumentUri Document => DocumentUri.From(Path.Combine(Root, "Fields.bas"));

    private EncapsulateFieldService Sut() => new(_rename, _parsing, _options);

    [TestMethod]
    public async Task AField_IsOfferedItsEncapsulation_WithItsEdit_OfTheVersionOfItsDocument()
    {
        var action = (await ActionsAsync(Handler(), At(1, 8))).Single();

        Assert.AreEqual(CodeActionHandler.RefactorEncapsulateField, action.Kind);
        var edit = action.Edit!.DocumentChanges!.Single().TextDocumentEdit!;
        Assert.AreEqual(Version, edit.TextDocument.Version);
        Assert.IsTrue(edit.Edits.Any(each => each.NewText.Contains("Private Type TFields")), "the private type is declared");
    }

    [TestMethod]
    public async Task AFieldPassedByRefOutsideItsModule_IsOfferedDisabled_WithTheChange_ToAClientThatShowsIt_AndTakesNoChangeAnnotations()
    {
        Assert.IsEmpty(await ActionsAsync(Handler(), At(2, 8)));

        var actions = await ActionsAsync(Handler(showsDisabled: true), At(2, 8));

        var action = actions.Single(each => each.Title == EncapsulateFieldService.Title());
        Assert.IsNull(action.Edit);
        StringAssert.Contains(action.Disabled!.Reason, "'count'");
        var all = actions.Single(each => each.Title == EncapsulateFieldService.AllTitle());
        StringAssert.Contains(all.Disabled!.Reason, "'count'");
    }

    // the changes of what the code does an encapsulation makes, of the field at a position alone or of every Public field with it: count, passed ByRef
    // outside its module, makes one. The test's premise.
    private async Task<IReadOnlyList<RefactorNotice>> ChangesAsync(int line, bool allFields = false)
    {
        var changes = (await Sut().PrepareAsync(Document.ToUri(), new SourcePosition(line, 8), CancellationToken.None)).Notices
            .Where(notice => notice.Kind is RefactorNoticeKind.Change && (allFields || notice.Item is null)).ToArray();
        Assert.IsNotEmpty(changes, "the encapsulation changes what the code does: the test needs another field if it does not");
        return changes;
    }

    [TestMethod]
    public async Task AFieldPassedByRefOutsideItsModule_IsSentItsEncapsulation_ForTheUserToConfirm_ToAClientThatTakesChangeAnnotations()
    {
        var changes = await ChangesAsync(2);

        var actions = await ActionsAsync(Handler(showsDisabled: true, annotations: true), At(2, 8));
        var action = actions.Single(each => each.Title == EncapsulateFieldService.Title());

        Assert.IsNull(action.Disabled, action.Disabled?.Reason);
        AssertConfirmed(action.Edit!, EncapsulateFieldService.Title(), changes);
        var accepted = await Sut().ApplyAsync(
            Document.ToUri(), new SourcePosition(2, 8), [], [.. changes.Select(change => change.Code)], CancellationToken.None);
        CollectionAssert.AreEqual(
            accepted.Edit!.Documents.SelectMany(document => document.Edits)
                .Select(each => (each.Range.Start.Line, each.Range.Start.Character, each.NewText)).ToArray(),
            EditsOf(action.Edit!).Select(each => (each.Range.Start.Line, each.Range.Start.Character, each.NewText)).ToArray(),
            "the edit is the encapsulation with the defaults, its changes accepted");
    }

    [TestMethod]
    public async Task AllTheFields_AreSentTheirEncapsulation_ForTheUserToConfirm_ToAClientThatTakesChangeAnnotations()
    {
        var changes = await ChangesAsync(1, allFields: true);

        var actions = await ActionsAsync(Handler(showsDisabled: true, annotations: true), At(1, 8));
        var all = actions.Single(each => each.Title == EncapsulateFieldService.AllTitle());

        Assert.IsNull(all.Disabled, all.Disabled?.Reason);
        AssertConfirmed(all.Edit!, EncapsulateFieldService.AllTitle(), changes);
    }

    [TestMethod]
    public async Task AnEncapsulationThatChangesWhatTheCodeDoes_IsSentConfirmed_WhenTheClientResolvesIt()
    {
        var changes = await ChangesAsync(2);
        var handler = Handler(resolvesEdits: true, annotations: true);

        var offered = (await ActionsAsync(handler, At(2, 8))).Single(each => each.Title == EncapsulateFieldService.Title());
        var resolved = await handler.Handle(offered, CancellationToken.None);

        Assert.IsNull(offered.Edit);
        AssertConfirmed(resolved.Edit!, EncapsulateFieldService.Title(), changes);
    }

    // MS-VBAL §3.4: at a use of a field a module the program reads from its live lines declares, the encapsulation is offered disabled, with why, and the list
    // of the other actions at that position is answered: the refusal is the encapsulation's, not the request's.
    [TestMethod]
    public async Task AFieldASplitModuleDeclares_IsOfferedDisabled_AtAUseInAnotherModule_AndTheListIsAnswered()
    {
        var uses = DocumentUri.From(Path.Combine(Root, "UsesCounter.bas"));

        var actions = await ActionsAsync(Handler(showsDisabled: true), At(2, 6), uses, allKinds: true);

        var action = actions.Single(each => each.Title == EncapsulateFieldService.Title());
        Assert.IsNull(action.Edit);
        StringAssert.Contains(action.Disabled!.Reason, "#If");
    }

    // every text edit carries the one annotation of the changes, which the user confirms: labeled with the refactoring, described with each change.
    private static void AssertConfirmed(WorkspaceEdit edit, string title, IReadOnlyList<RefactorNotice> changes)
    {
        var annotation = edit.ChangeAnnotations!.Single();
        Assert.AreEqual(title, annotation.Value.Label);
        Assert.IsTrue(annotation.Value.NeedsConfirmation);
        foreach (var change in changes)
        {
            StringAssert.Contains(annotation.Value.Description, change.Message);
        }

        var edits = EditsOf(edit).ToArray();
        Assert.IsNotEmpty(edits);
        Assert.IsTrue(
            edits.All(each => each is AnnotatedTextEdit annotated && annotated.AnnotationId.Identifier == annotation.Key.Identifier),
            "every edit is annotated");
    }

    private static IEnumerable<TextEdit> EditsOf(WorkspaceEdit edit) => edit.DocumentChanges!.SelectMany(document => document.TextDocumentEdit!.Edits);

    [TestMethod]
    public async Task AllTheFields_AreOfferedTheirEncapsulation_WhichIsDisabledWhenOneOfThemChangesWhatTheCodeDoes_AndRefusedWhenResolved()
    {
        var offered = await ActionsAsync(Handler(showsDisabled: true), At(1, 8));
        var all = offered.Single(each => each.Title == EncapsulateFieldService.AllTitle());
        Assert.AreEqual(CodeActionHandler.RefactorEncapsulateField, all.Kind);
        StringAssert.Contains(all.Disabled!.Reason, "'count'");

        var handler = Handler(resolvesEdits: true);
        var action = (await ActionsAsync(handler, At(1, 8))).Single();
        var data = (JObject)((JObject)action.Data!).DeepClone();
        data["allFields"] = true;
        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => handler.Handle(new CodeAction { Title = EncapsulateFieldService.AllTitle(), Kind = action.Kind, Data = data }, CancellationToken.None));
        StringAssert.Contains(refused.Message, "'count'");
    }

    [TestMethod]
    public async Task ARefusedField_IsOfferedDisabled_WithWhy_ToAClientThatShowsIt()
    {
        Assert.IsEmpty(await ActionsAsync(Handler(), At(3, 9)));

        var action = (await ActionsAsync(Handler(showsDisabled: true), At(3, 9))).Single();

        Assert.IsNull(action.Edit);
        StringAssert.Contains(action.Disabled!.Reason, "'hidden'");
    }

    [TestMethod]
    public async Task AFieldAMidStatementWritesOutsideItsModule_IsOfferedDisabled_WithWhy_ToAClientThatShowsIt()
    {
        var texts = DocumentUri.From(Path.Combine(Root, "Texts.bas"));
        Assert.IsEmpty(await ActionsAsync(Handler(), At(1, 8), texts));

        var action = (await ActionsAsync(Handler(showsDisabled: true), At(1, 8), texts)).Single();

        Assert.IsNull(action.Edit);
        StringAssert.Contains(action.Disabled!.Reason, "'label'");
        StringAssert.Contains(action.Disabled!.Reason, "Mid");
    }

    [TestMethod]
    public async Task AFieldAMidStatementWritesInsideItsModule_IsOfferedItsEncapsulation_TheMidWritingTheState()
    {
        var actions = await ActionsAsync(Handler(showsDisabled: true), At(2, 8), DocumentUri.From(Path.Combine(Root, "Texts.bas")));
        var action = actions.Single(each => each.Title == EncapsulateFieldService.Title());

        Assert.IsNull(action.Disabled, action.Disabled?.Reason);
        var edits = action.Edit!.DocumentChanges!.Single().TextDocumentEdit!.Edits;
        Assert.IsTrue(edits.Any(each => each.NewText.Contains("this.note")), "the Mid writes the state");
    }

    [TestMethod]
    public async Task APositionThatNamesNoField_IsOfferedNothing_EvenToAClientThatShowsDisabledActions()
        => Assert.IsEmpty(await ActionsAsync(Handler(showsDisabled: true), At(5, 4)));

    [TestMethod]
    public async Task AnEncapsulationResolved_GetsItsEdit_AndIsRefused_OnceItsDocumentChanged()
    {
        var handler = Handler(resolvesEdits: true);
        var action = (await ActionsAsync(handler, At(1, 8))).Single();
        Assert.IsNull(action.Edit);

        var resolved = await handler.Handle(action, CancellationToken.None);
        Assert.IsTrue(resolved.Edit!.DocumentChanges!.Single().TextDocumentEdit!.Edits.Any(each => each.NewText.Contains("Private Type TFields")));

        ((JObject)action.Data!)["version"] = Version - 1;
        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => handler.Handle(action, CancellationToken.None));
        Assert.AreEqual(EncapsulateFieldService.DocumentChanged(), refused.Message);
    }

    [TestMethod]
    public async Task TheDialogsAnswers_AreTakenByApply_AndTheBackingFieldNameIsChecked()
    {
        _capabilities.Expects(Arg.Any<Func<RDCore.SDK.Client.LanguageServerCapabilities, RDCore.SDK.Client.CorePlatformClientCapability>>()).Returns(true);
        var range = new RDCore.SDK.Model.Source.SourceRange(1, 8, 1, 8);
        RefactorAnswer[] answers =
        [
            new() { Id = EncapsulateFieldService.ModeChoice, Value = EncapsulateFieldService.BackingFieldMode },
            new() { Id = EncapsulateFieldService.BackingFieldChoice, Value = "hidden" },
        ];

        var checkedName = await new RefactorIdentifierCheckHandler(
            new ExtractMethodService(_rename, _parsing, _options, NoEditorDiagnostics.Service()), _capabilities, Sut()).Handle(
            new RefactorCheckIdentifierRequest { Kind = RefactoringKinds.EncapsulateField, Uri = Document.ToUri(), Range = range, Answers = answers }, CancellationToken.None);
        Assert.AreEqual("encapsulateField.nameTaken", checkedName.Notices.Single().Code);

        answers[1] = new() { Id = EncapsulateFieldService.BackingFieldChoice, Value = "mTotal" };
        var applied = await new RefactorApplyHandler(
            new ExtractMethodService(_rename, _parsing, _options, NoEditorDiagnostics.Service()), _capabilities, Sut()).Handle(
            new RefactorApplyRequest { Kind = RefactoringKinds.EncapsulateField, Uri = Document.ToUri(), Range = range, Answers = answers }, CancellationToken.None);
        Assert.IsTrue(applied.Documents.Single().Edits.Any(each => each.NewText.Contains("Private mTotal As Long")));
    }

    [TestMethod]
    public async Task AClientWithADialog_IsOfferedTheRefactorCommand_AndTheRefactorRequestsServeItByItsKind()
    {
        _capabilities.Expects(Arg.Any<Func<RDCore.SDK.Client.LanguageServerCapabilities, RDCore.SDK.Client.CorePlatformClientCapability>>()).Returns(true);

        var action = (await ActionsAsync(Handler(), At(2, 8))).Single();
        Assert.AreEqual(RefactoringCommands.Refactor, action.Command!.Name);

        var range = new RDCore.SDK.Model.Source.SourceRange(2, 8, 2, 8);
        var prepared = await new RefactorPrepareHandler(
            new ExtractMethodService(_rename, _parsing, _options, NoEditorDiagnostics.Service()), _capabilities, Sut()).Handle(
            new RefactorPrepareRequest { Kind = RefactoringKinds.EncapsulateField, Uri = Document.ToUri(), Range = range }, CancellationToken.None);
        Assert.AreEqual(EncapsulateFieldService.PassedByRefCode, prepared.Notices.Single().Code);

        var applied = await new RefactorApplyHandler(
            new ExtractMethodService(_rename, _parsing, _options, NoEditorDiagnostics.Service()), _capabilities, Sut()).Handle(
            new RefactorApplyRequest { Kind = RefactoringKinds.EncapsulateField, Uri = Document.ToUri(), Range = range, Accepted = [EncapsulateFieldService.PassedByRefCode] },
            CancellationToken.None);
        Assert.IsTrue(applied.Documents.Single().Edits.Any(each => each.NewText.Contains("Public Property Get count() As Long")));

        var apply = new RefactorApplyHandler(new ExtractMethodService(_rename, _parsing, _options, NoEditorDiagnostics.Service()), _capabilities, Sut());
        await Assert.ThrowsExactlyAsync<RpcErrorException>(() => apply.Handle(
            new RefactorApplyRequest { Kind = RefactoringKinds.EncapsulateField, Uri = Document.ToUri(), Range = range }, CancellationToken.None));
    }

    private static Range At(int line, int character) => new(line, character, line, character);

    private CodeActionHandler Handler(bool showsDisabled = false, bool resolvesEdits = false, bool annotations = false)
    {
        var handler = new CodeActionHandler(_rename, _documents, new System.IO.Abstractions.TestingHelpers.MockFileSystem(),
            new ExtractMethodService(_rename, _parsing, _options, NoEditorDiagnostics.Service()),
            new MoveMemberService(_rename, _parsing), _capabilities, new OmniSharp.Extensions.LanguageServer.Protocol.Serialization.LspSerializer(), encapsulateField: Sut());
        ((IRegistration<CodeActionRegistrationOptions, CodeActionCapability>)handler).GetRegistrationOptions(new(), new ClientCapabilities
        {
            Workspace = new()
            {
                WorkspaceEdit = new WorkspaceEditCapability
                {
                    DocumentChanges = true, ChangeAnnotationSupport = annotations ? new WorkspaceEditSupportCapabilitiesChangeAnnotationSupport() : null,
                },
            },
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

    // the encapsulations a client is offered for a range, among the code actions of the document: Fields.bas, unless another is named.
    private static async Task<IReadOnlyList<CodeAction>> ActionsAsync(
        CodeActionHandler handler, Range range, DocumentUri? document = null, bool allKinds = false)
    {
        var actions = await handler.Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(document ?? Document),
            Range = range,
            Context = new CodeActionContext
            {
                Diagnostics = new Container<Diagnostic>(), Only = allKinds ? null : new Container<CodeActionKind>(CodeActionHandler.RefactorEncapsulateField),
            },
        }, CancellationToken.None);
        return [.. actions!.Select(action => action.CodeAction!)];
    }
}
