using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Symbols;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// Implement Interface asked of a range of a document: the procedures an <c>Implements</c> directive or a <c>WithEvents</c> variable calls for, written after the
/// class's last procedure, with the interface's parameters and types, a call to the class's own member where it has one, and error 5 where it has none; what is
/// not offered, and what is refused; the code action that offers it; and the program, run in RDCore's runtime, as the procedures leave it.
/// </summary>
[TestClass]
public sealed class ImplementInterfaceServiceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-implementinterface-ws");

    private const string ClassHeader = "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\n";

    private const string IShape = ClassHeader +
        "Attribute VB_Name = \"IShape\"\r\n" +
        "Option Explicit\r\n" +
        "Public Label As String\r\n" +
        "Public Owner As Object\r\n" +
        "\r\n" +
        "Public Function Area(ByVal factor As Double, Optional ByVal digits As Long = 2) As Double\r\n" +
        "End Function\r\n" +
        "\r\n" +
        "Public Sub Draw(canvas As Collection)\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Property Get Tag() As Variant\r\n" +
        "End Property\r\n" +
        "\r\n" +
        "Public Property Let Tag(ByVal value As Variant)\r\n" +
        "End Property\r\n";

    // line 6 is the directive; Area is the class's own, and implements IShape.Area by a call.
    private const string Square = ClassHeader +
        "Attribute VB_Name = \"Square\"\r\n" +
        "Option Explicit\r\n" +
        "Implements IShape\r\n" +
        "\r\n" +
        "Public Function Area(ByVal factor As Double, Optional ByVal digits As Long = 2) As Double\r\n" +
        "    Area = 4 * factor\r\n" +
        "End Function\r\n";

    private const string Todo = "    Err.Raise 5 'TODO implement interface member\r\n";

    private const string SquareStubs =
        "Private Property Get IShape_Label() As String\r\n" + Todo + "End Property\r\n" +
        "\r\n" +
        "Private Property Let IShape_Label(ByVal value As String)\r\n" + Todo + "End Property\r\n" +
        "\r\n" +
        "Private Property Get IShape_Owner() As Object\r\n" + Todo + "End Property\r\n" +
        "\r\n" +
        "Private Property Set IShape_Owner(ByVal value As Object)\r\n" + Todo + "End Property\r\n" +
        "\r\n" +
        "Private Function IShape_Area(ByVal factor As Double, Optional ByVal digits As Long = 2) As Double\r\n" +
        "    IShape_Area = Area(factor, digits)\r\n" +
        "End Function\r\n" +
        "\r\n" +
        "Private Sub IShape_Draw(ByRef canvas As Collection)\r\n" + Todo + "End Sub\r\n" +
        "\r\n" +
        "Private Property Get IShape_Tag() As Variant\r\n" + Todo + "End Property\r\n" +
        "\r\n" +
        "Private Property Let IShape_Tag(ByVal value As Variant)\r\n" + Todo + "End Property\r\n";

    private const string Button = ClassHeader +
        "Attribute VB_Name = \"Button\"\r\n" +
        "Option Explicit\r\n" +
        "Public Event Clicked(ByVal x As Long)\r\n" +
        "Public Event Closing(Cancel As Boolean)\r\n" +
        "\r\n" +
        "Public Sub Click(ByVal x As Long)\r\n" +
        "    RaiseEvent Clicked(x)\r\n" +
        "    Dim cancelled As Boolean\r\n" +
        "    RaiseEvent Closing(cancelled)\r\n" +
        "    Debug.Print \"closing cancelled: \" & cancelled\r\n" +
        "End Sub\r\n";

    // line 6 is the WithEvents variable; Clicked has its handler, and Closing has none.
    private const string Panel = ClassHeader +
        "Attribute VB_Name = \"Panel\"\r\n" +
        "Option Explicit\r\n" +
        "Private WithEvents btn As Button\r\n" +
        "\r\n" +
        "Public Sub Init()\r\n" +
        "    Set btn = New Button\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Sub Press()\r\n" +
        "    btn.Click 7\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Private Sub btn_Clicked(ByVal x As Long)\r\n" +
        "    Debug.Print \"clicked \" & x\r\n" +
        "End Sub\r\n";

    private const string IGreet = ClassHeader +
        "Attribute VB_Name = \"IGreet\"\r\n" +
        "Option Explicit\r\n" +
        "Public Sub Hello()\r\n" +
        "End Sub\r\n";

    // implements IGreet already.
    private const string Greeter = ClassHeader +
        "Attribute VB_Name = \"Greeter\"\r\n" +
        "Option Explicit\r\n" +
        "Implements IGreet\r\n" +
        "\r\n" +
        "Private Sub IGreet_Hello()\r\n" +
        "End Sub\r\n";

    // its only procedure is in a branch of an #If block, and so is the end of its declarations.
    private const string Branchy = ClassHeader +
        "Attribute VB_Name = \"Branchy\"\r\n" +
        "Option Explicit\r\n" +
        "Implements IGreet\r\n" +
        "#If VBA7 Then\r\n" +
        "Public Sub Other()\r\n" +
        "End Sub\r\n" +
        "#End If\r\n";

    // an interface of two members.
    private const string IGreeting = ClassHeader +
        "Attribute VB_Name = \"IGreeting\"\r\n" +
        "Option Explicit\r\n" +
        "Public Sub Hello()\r\n" +
        "End Sub\r\n" +
        "\r\n" +
        "Public Sub Bye()\r\n" +
        "End Sub\r\n";

    // implements IGreeting (line 6), and declares in a branch of an #If block what the interface's Hello is implemented as.
    private static string Hiding(string name, string condition, string declaration) => ClassHeader +
        $"Attribute VB_Name = \"{name}\"\r\n" +
        "Option Explicit\r\n" +
        "Implements IGreeting\r\n" +
        $"#If {condition} Then\r\n" +
        declaration +
        "#End If\r\n" +
        "\r\n" +
        "Public Sub Other()\r\n" +
        "End Sub\r\n";

    private static readonly string DeadSub = Hiding("DeadSub", "0", "Private Sub IGreeting_Hello()\r\nEnd Sub\r\n");
    private static readonly string LiveSub = Hiding("LiveSub", "1", "Private Sub IGreeting_Hello()\r\nEnd Sub\r\n");
    private static readonly string DeadVariable = Hiding("DeadVariable", "0", "Private IGreeting_Hello As Long\r\n");

    // a Class block of a .bas (RD-VBAL §5.1, which the workspace allows), line 1, that implements IGreet (line 6); the dead branch names two more interfaces.
    private const string Blocks =
        "Attribute VB_Name = \"Blocks\"\r\n" +
        "Class Tag\r\n" +
        "#If False Then\r\nImplements IGreeting\r\nImplements IShape\r\n#End If\r\n" +
        "Implements IGreet\r\n" +
        "End Class\r\n";

    // a library whose interface has an indexed Property Get, and a class that implements it (line 6).
    private static readonly LibraryDescription Grids = new()
    {
        Name = "Grids",
        Classes =
        [
            new ClassDescription
            {
                Name = "IGrid",
                Members =
                [
                    new MemberDescription
                    {
                        Name = "Cell", Kind = MemberKind.PropertyGet, Type = "String",
                        Parameters = [new ParameterDescription { Name = "Row", Type = "Long", IsByVal = true }],
                    },
                ],
            },
            new ClassDescription
            {
                Name = "IFeed",
                Members =
                [
                    new MemberDescription
                    {
                        Name = "Refresh", Kind = MemberKind.Method, Type = "Variant()",
                        Parameters = [new ParameterDescription { Name = "Values", Type = "Long()" }],
                    },
                ],
            },
        ],
    };

    private const string Sheet = ClassHeader +
        "Attribute VB_Name = \"Sheet\"\r\n" +
        "Option Explicit\r\n" +
        "Implements Grids.IGrid\r\n";

    private const string Feed = ClassHeader +
        "Attribute VB_Name = \"Feed\"\r\n" +
        "Option Explicit\r\n" +
        "Implements Grids.IFeed\r\n";

    private const int Version = 4;

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IOptions<SdkAppOptions> _options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba", FileLevelStatements = true } });
    private readonly Dictionary<Uri, ModuleParseResult> _parses = [];
    private readonly ModuleLiveBranches _liveBranches;
    private readonly RenameService _rename;
    private readonly ImplementInterfaceService _service;

    public ImplementInterfaceServiceTests()
    {
        _documents.WorkspaceRoot.Returns(Root);
        WorkspaceDocument[] documents =
        [
            new("IShape.cls", Root, IShape, version: 1), new("Square.cls", Root, Square, version: Version), new("Button.cls", Root, Button, version: 1),
            new("Panel.cls", Root, Panel, version: Version), new("IGreet.cls", Root, IGreet, version: 1), new("Greeter.cls", Root, Greeter, version: 1),
            new("Branchy.cls", Root, Branchy, version: 1), new("IGreeting.cls", Root, IGreeting, version: 1), new("DeadSub.cls", Root, DeadSub, version: 1),
            new("LiveSub.cls", Root, LiveSub, version: 1),
            new("DeadVariable.cls", Root, DeadVariable, version: 1), new("Sheet.cls", Root, Sheet, version: Version),
            new("Feed.cls", Root, Feed, version: Version), new("Blocks.bas", Root, Blocks, version: Version),
        ];
        _documents.GetAllDocuments().Returns(documents);
        // the client has them open, so their edits name the version it has.
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var document in documents)
        {
            var uri = document.Id.Uri.ToUri();
            var parse = FileLevelStatementsOn.Parser().Parse(uri, document.Text);
            if (document.Text == Blocks)
            {
                // as the parsing service keeps it once the host has said which branch is dead.
                parse = parse.WithExcludedDirectives(TestDeadBranches.HoldingLine(parse, document.Text, "Implements IShape"));
            }

            _parses[uri] = parse;
            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
            _parsing.TryGetCached(uri, document.Version, out Arg.Any<ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        }

        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(FileLevelStatementsOn.Parser().Parse(call.Arg<Uri>(), call.Arg<string>())));

        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(),
                ReferencedLibraries.Load(new InMemoryLibrarySource(Grids), ["Grids"], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        _liveBranches = new ModuleLiveBranches(_documents, _parsing);
        _rename = new RenameService(
            _documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, _options), libraries, _options, NullLogger<RenameService>.Instance,
            OneProject.Registry(),
            liveBranches: _liveBranches);
        _service = new ImplementInterfaceService(_rename, _parsing, _options);
    }

    private static Uri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName)).ToUri();

    private static SourceRange At(int line, int character) => new(line, character, line, character);

    [TestMethod]
    [DataRow(0, DisplayName = "at the start of the directive")]
    [DataRow(14, DisplayName = "on the interface's name")]
    public async Task AnImplementsDirective_IsImplemented_AfterTheClassesLastProcedure(int character)
    {
        var answer = await _service.ImplementAsync(Document("Square.cls"), At(6, character), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(Version, answer.Version);
        Assert.AreEqual(Square + "\r\n" + SquareStubs, DeclarationEdits.ApplyTo(Square, answer.Edits!));
    }

    [TestMethod]
    public async Task ALibrarysPropertyGet_IsImplementedWithItsParameters_AndItsType()
    {
        var answer = await _service.ImplementAsync(Document("Sheet.cls"), At(6, 0), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        StringAssert.Contains(DeclarationEdits.ApplyTo(Sheet, answer.Edits!), "Private Property Get IGrid_Cell(ByVal Row As Long) As String\r\n");
    }

    // MS-VBAL §5.3.1.4, §5.3.1.5: an array result is written with its parentheses after the type, an array parameter with its own after the name.
    [TestMethod]
    public async Task ALibrarysArrayResult_AndArrayParameter_AreWrittenAsTheInterfaceDeclaresThem()
    {
        var answer = await _service.ImplementAsync(Document("Feed.cls"), At(6, 0), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        StringAssert.Contains(DeclarationEdits.ApplyTo(Feed, answer.Edits!), "Private Function IFeed_Refresh(ByRef Values() As Long) As Variant()\r\n");
    }

    [TestMethod]
    public async Task AWithEventsVariable_HasAHandlerToWrite_ForEachEventItHasNone()
    {
        var answer = await _service.ImplementAsync(Document("Panel.cls"), At(6, 20), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(Panel + "\r\nPrivate Sub btn_Closing(ByRef Cancel As Boolean)\r\n    Exit Sub 'TODO handle the event\r\nEnd Sub\r\n", DeclarationEdits.ApplyTo(Panel, answer.Edits!));
    }

    [TestMethod]
    public async Task TheOffer_IsTitledForTheInterface_OrForTheVariable()
    {
        var implements = await _service.OfferAsync(Document("Square.cls"), At(6, 3), CancellationToken.None);
        var withEvents = await _service.OfferAsync(Document("Panel.cls"), At(6, 3), CancellationToken.None);

        Assert.AreEqual("Implement interface 'IShape'", implements?.Title);
        Assert.IsNull(implements?.Refusal);
        Assert.AreEqual("Handle the events of 'btn'", withEvents?.Title);
    }

    [TestMethod]
    [DataRow("Square.cls", 8, DisplayName = "a line with no directive and no WithEvents variable")]
    [DataRow("Greeter.cls", 6, DisplayName = "a directive whose interface is implemented")]
    [DataRow("IShape.cls", 6, DisplayName = "a standard member of an interface")]
    public async Task NothingIsOffered_Where_(string document, int line)
    {
        Assert.IsNull(await _service.OfferAsync(Document(document), At(line, 0), CancellationToken.None));
    }

    [TestMethod]
    public async Task WhereTheProceduresWouldBeInABranchOfAnIfBlock_TheImplementationIsRefused()
    {
        var offer = await _service.OfferAsync(Document("Branchy.cls"), At(6, 0), CancellationToken.None);
        var answer = await _service.ImplementAsync(Document("Branchy.cls"), At(6, 0), CancellationToken.None);

        Assert.IsNotNull(offer?.Refusal);
        StringAssert.Contains(offer.Refusal, "#If");
        Assert.AreEqual(offer.Refusal, answer.Refusal);
        Assert.IsNull(answer.Edits);
    }

    // ---- a branch of an #If block that is not live, as the environment host evaluated it (MS-VBAL §3.4) ----

    // what the host says of a document's #If block when the module's symbols are defined: its #If branch dead, or no branch.
    private void HostEvaluated(string fileName, bool ifBranchIsDead)
    {
        var parse = _parses[Document(fileName)];
        var ifBranch = parse.PrecompilerTrivia.SelectMany(node => node.Descendants().Prepend(node)).OfType<PrecompilerIfBlockStatementNode>().First()
            .Children.OfType<PrecompilerTriviaNode>().First();
        _liveBranches.Record(parse, ifBranchIsDead ? [ifBranch.SourceLocation] : []);
        Assert.IsNotNull(_liveBranches.DeadTestFor(parse), "the host's evaluation is known of the document as it reads");
    }

    private const string HelloStub = "\r\nPrivate Sub IGreeting_Hello()\r\n" + Todo + "End Sub\r\n";
    private const string ByeStub = "\r\nPrivate Sub IGreeting_Bye()\r\n" + Todo + "End Sub\r\n";

    [TestMethod]
    [DataRow("DeadSub", DisplayName = "a procedure of the stub's name")]
    [DataRow("DeadVariable", DisplayName = "a variable of the stub's name")]
    public async Task WhatADeadBranchDeclares_IsNoMemberOfTheClass_AndTheStubIsWritten(string name)
    {
        var text = name == "DeadSub" ? DeadSub : DeadVariable;
        HostEvaluated(name + ".cls", ifBranchIsDead: true);

        var answer = await _service.ImplementAsync(Document(name + ".cls"), At(6, 0), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(text + HelloStub + ByeStub, DeclarationEdits.ApplyTo(text, answer.Edits!));
    }

    [TestMethod]
    public async Task WhatALiveBranchDeclares_IsAMemberOfTheClass_AndOnlyTheOtherStubIsWritten()
    {
        HostEvaluated("LiveSub.cls", ifBranchIsDead: false);

        var answer = await _service.ImplementAsync(Document("LiveSub.cls"), At(6, 0), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(LiveSub + ByeStub, DeclarationEdits.ApplyTo(LiveSub, answer.Edits!));
    }

    // the stub is written in live code: once the constant makes the branch live, the class declares the procedure twice, as when the stub is written by hand.
    [TestMethod]
    public async Task TheDeadBranchMadeLive_DeclaresTheProcedureTheStubDeclares_ASecondTime()
    {
        HostEvaluated("DeadSub.cls", ifBranchIsDead: true);
        var answer = await _service.ImplementAsync(Document("DeadSub.cls"), At(6, 0), CancellationToken.None);
        Assert.IsNull(answer.Refusal, answer.Refusal);

        var turnedOn = DeclarationEdits.ApplyTo(DeadSub, answer.Edits!).Replace("#If 0 Then", "#If 1 Then");
        var parse = new ModuleParser().Parse(Document("DeadSub.cls"), turnedOn);
        var errors = DeclarationStaticSemanticsEvaluator.CheckSyntax(parse.SyntaxTree!, ConditionalCompilationBlocks.Of(parse.PrecompilerTrivia));

        var ambiguous = Assert.ContainsSingle(errors.Where(error => error.ErrorId == (int)VBCompileErrorId.AmbiguousName));
        Assert.AreEqual(DeadSub.Split("\r\n").Length + 1, ambiguous.Location.Range.Start.Line + 1, "the stub, after the class's last line and the blank one");
    }

    [TestMethod]
    public async Task ADirectiveOfADeadBranchInAClassBlock_AsksForNoMember_OfTheEditedClass()
    {
        HostEvaluated("Blocks.bas", ifBranchIsDead: true);

        var answer = await _service.ImplementAsync(Document("Blocks.bas"), At(6, 0), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        var edited = DeclarationEdits.ApplyTo(Blocks, answer.Edits!);
        StringAssert.Contains(edited, "Private Sub IGreet_Hello()\r\n");
        Assert.IsTrue(edited.IndexOf("IGreet_Hello", StringComparison.Ordinal) < edited.IndexOf("End Class", StringComparison.Ordinal), edited);
    }

    // ---- the code action ----

    [TestMethod]
    public async Task TheCodeAction_IsPreferred_HasItsEdit_AndFixesTheDiagnosticOfTheDirective()
    {
        var notImplemented = new Diagnostic { Code = "VBC09329", Range = new Range(6, 0, 6, 17), Message = "not implemented" };
        var elsewhere = new Diagnostic { Code = "VBC09329", Range = new Range(9, 0, 9, 4), Message = "elsewhere" };

        var action = (await ActionsAsync(Handler(), Document("Square.cls"), new Range(6, 2, 6, 2), notImplemented, elsewhere)).Single();

        Assert.AreEqual(RefactoringKinds.ImplementInterface, action.Kind.ToString());
        Assert.IsTrue(action.IsPreferred);
        Assert.AreSame(notImplemented, action.Diagnostics!.Single());
        var edits = action.Edit!.DocumentChanges!.Single().TextDocumentEdit!;
        Assert.AreEqual(Version, edits.TextDocument.Version);
    }

    // the action that fixes the diagnostic is a quick fix for a client that asks for fixes, once for one that asks for everything, and the refactoring for one that
    // asks for refactorings. A client that asks for fixes is offered nothing where no diagnostic is fixed.
    [TestMethod]
    [DataRow("quickfix", "quickfix", false, DisplayName = "asked for the fixes")]
    [DataRow("quickfix", "quickfix", true, DisplayName = "asked for the fixes, edit resolved")]
    [DataRow(null, "quickfix", false, DisplayName = "asked for everything")]
    [DataRow("refactor", RefactoringKinds.ImplementInterface, false, DisplayName = "asked for the refactorings")]
    public async Task TheCodeAction_FixesTheDiagnosticOfTheDirective_AsAQuickFix_UnlessOnlyRefactoringsAreAsked(string? only, string kind, bool resolvesEdits)
    {
        var notImplemented = new Diagnostic { Code = "VBC09329", Range = new Range(6, 0, 6, 17), Message = "not implemented" };

        var handler = Handler(resolvesEdits: resolvesEdits);
        var action = (await ActionsAsync(handler, only, Document("Square.cls"), new Range(6, 2, 6, 2), notImplemented)).Single();
        if (resolvesEdits)
        {
            Assert.IsNull(action.Edit, "premise: the edit is made when the action is resolved");
            action = await handler.Handle(action, CancellationToken.None);
        }

        var unfixed = await ActionsAsync(Handler(), "quickfix", Document("Square.cls"), new Range(6, 2, 6, 2));

        Assert.AreEqual(kind, action.Kind.ToString());
        Assert.AreSame(notImplemented, action.Diagnostics!.Single());
        Assert.IsEmpty(unfixed);
    }

    [TestMethod]
    public async Task TheCodeAction_IsResolvedToItsEdit_ForAClientThatResolvesIt()
    {
        var handler = Handler(resolvesEdits: true);
        var offered = (await ActionsAsync(handler, Document("Panel.cls"), new Range(6, 0, 6, 0))).Single();

        var resolved = await handler.Handle(offered, CancellationToken.None);

        Assert.IsNull(offered.Edit);
        Assert.AreEqual("Private Sub btn_Closing(ByRef Cancel As Boolean)\r\n    Exit Sub 'TODO handle the event\r\nEnd Sub", resolved.Edit!.DocumentChanges!.Single().TextDocumentEdit!.Edits.Single().NewText.Trim());
    }

    [TestMethod]
    public async Task ARefusedImplementation_IsOfferedDisabled_ToAClientThatShowsIt()
    {
        var shown = (await ActionsAsync(Handler(showsDisabled: true), Document("Branchy.cls"), new Range(6, 0, 6, 0))).Single();
        var hidden = await ActionsAsync(Handler(), Document("Branchy.cls"), new Range(6, 0, 6, 0));

        StringAssert.Contains(shown.Disabled?.Reason, "#If");
        Assert.IsEmpty(hidden);
    }

    // the finding is fixed for its own range, whatever range the request is for: a selection of the whole module is offered the one fix of it.
    [TestMethod]
    public async Task TheFixOfAFinding_IsOfferedOnce_ForARequestOverAWiderRangeThanTheFinding()
    {
        var notImplemented = new Diagnostic { Code = "VBC09329", Range = new Range(6, 0, 6, 17), Message = "not implemented" };

        var actions = await ActionsAsync(Handler(), "quickfix", Document("Square.cls"), new Range(0, 0, 12, 0), notImplemented);

        var action = actions.Single(each => each.Kind == CodeActionKind.QuickFix);
        Assert.AreSame(notImplemented, action.Diagnostics!.Single());
        Assert.IsNotNull(action.Edit);
    }

    // a refused implementation is the disabled quick fix of its finding, with why, to a client that shows it so.
    [TestMethod]
    public async Task ARefusedImplementation_IsTheDisabledQuickFixOfItsFinding_ToAClientThatShowsIt()
    {
        var notImplemented = new Diagnostic { Code = "VBC09329", Range = new Range(6, 0, 6, 17), Message = "not implemented" };

        var shown = await ActionsAsync(Handler(showsDisabled: true), "quickfix", Document("Branchy.cls"), new Range(0, 0, 12, 0), notImplemented);
        var hidden = await ActionsAsync(Handler(), "quickfix", Document("Branchy.cls"), new Range(0, 0, 12, 0), notImplemented);

        var action = shown.Single();
        Assert.AreEqual(CodeActionKind.QuickFix, action.Kind);
        StringAssert.Contains(action.Disabled?.Reason, "#If");
        Assert.AreSame(notImplemented, action.Diagnostics!.Single());
        Assert.IsNull(action.Edit);
        Assert.IsEmpty(hidden);
    }

    private CodeActionHandler Handler(bool showsDisabled = false, bool resolvesEdits = false)
    {
        var handler = new CodeActionHandler(_rename, _documents, new System.IO.Abstractions.TestingHelpers.MockFileSystem(),
            new ExtractMethodService(_rename, _parsing, _options, NoEditorDiagnostics.Service()),
            new MoveMemberService(_rename, _parsing), Substitute.For<IPlatformClientCapabilitiesService>(), new OmniSharp.Extensions.LanguageServer.Protocol.Serialization.LspSerializer(),
            implementInterface: _service);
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
            Workspace = new WorkspaceClientCapabilities { WorkspaceEdit = new WorkspaceEditCapability { DocumentChanges = true } },
        });
        return handler;
    }

    // the implementations a client is offered for a range, among the code actions of the document.
    private static Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, Uri document, Range range, params Diagnostic[] diagnostics)
        => ActionsAsync(handler, RefactoringKinds.ImplementInterface, document, range, diagnostics);

    // only: the kind the client asks for, none for every kind.
    private static async Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, string? only, Uri document, Range range, params Diagnostic[] diagnostics)
    {
        var actions = await handler.Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(DocumentUri.From(document)),
            Range = range,
            Context = new CodeActionContext
            {
                Diagnostics = new Container<Diagnostic>(diagnostics),
                Only = only is null ? null : new Container<CodeActionKind>(new CodeActionKind(only)),
            },
        }, CancellationToken.None);
        return [.. actions!.Select(action => action.CodeAction!)];
    }

    // ---- the program, before and after ----

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ThroughTheInterface_AMemberTheClassHas_IsCalled_AndAnyOtherRaisesError5()
    {
        var answer = await _service.ImplementAsync(Document("Square.cls"), At(6, 0), CancellationToken.None);
        var implemented = DeclarationEdits.ApplyTo(Square, answer.Edits!);
        const string program =
            "Attribute VB_Name = \"Program\"\r\n" +
            "Option Explicit\r\n" +
            "Public Sub Main()\r\n" +
            "    Dim s As IShape\r\n" +
            "    Set s = New Square\r\n" +
            "    Debug.Print s.Area(2)\r\n" +
            "    On Error Resume Next\r\n" +
            "    s.Label = \"x\"\r\n" +
            "    Debug.Print Err.Number\r\n" +
            "End Sub\r\n";

        var output = await ModuleWorkspace.RunAsync([("IShape", IShape), ("Square", implemented)], program);

        CollectionAssert.AreEqual(new[] { "8", "5" }, output.Select(line => line.Trim()).ToArray(), string.Join(" | ", output));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheHandlersWritten_ChangeNothingTheProgramDoes()
    {
        var answer = await _service.ImplementAsync(Document("Panel.cls"), At(6, 0), CancellationToken.None);
        var handled = DeclarationEdits.ApplyTo(Panel, answer.Edits!);
        const string program =
            "Attribute VB_Name = \"Program\"\r\n" +
            "Option Explicit\r\n" +
            "Public Sub Main()\r\n" +
            "    Dim p As Panel\r\n" +
            "    Set p = New Panel\r\n" +
            "    p.Init\r\n" +
            "    p.Press\r\n" +
            "End Sub\r\n";

        var before = await ModuleWorkspace.RunAsync([("Button", Button), ("Panel", Panel)], program);
        var after = await ModuleWorkspace.RunAsync([("Button", Button), ("Panel", handled)], program);

        CollectionAssert.AreEqual(new[] { "clicked 7", "closing cancelled: False" }, before.Select(line => line.Trim()).ToArray(), string.Join(" | ", before));
        CollectionAssert.AreEqual(before, after);
    }

    // ---- the diagnostics, before and after ----

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Square", 6, DisplayName = "an Implements directive")]
    [DataRow("Panel", 6, DisplayName = "a WithEvents variable")]
    public async Task AcceptingTheImplementation_LeavesNoNewDiagnostic(string module, int line)
    {
        var sources = new Dictionary<string, string> { ["IShape"] = IShape, ["Square"] = Square, ["Button"] = Button, ["Panel"] = Panel };
        var answer = await _service.ImplementAsync(Document(module + ".cls"), At(line, 0), CancellationToken.None);
        Assert.IsNull(answer.Refusal, answer.Refusal);

        var before = await FindingsAsync(sources, module);
        sources[module] = DeclarationEdits.ApplyTo(sources[module], answer.Edits!);
        var after = await FindingsAsync(sources, module);

        // a finding is new when there are more of its code than there were.
        var added = after.Where(finding => after.Count(other => other.Code == finding.Code) > before.Count(other => other.Code == finding.Code)).ToArray();
        Assert.IsEmpty(added, string.Join("; ", added.Select(finding => $"{finding.Code} at line {finding.Range.Start.Line}: {finding.Message}")));
    }

    // every finding of every analyzer of the platform, with the default options, for one class module of a workspace as the host models it.
    private static async Task<AnalyzerFinding[]> FindingsAsync(IReadOnlyDictionary<string, string> classes, string module)
    {
        var payload = await ModuleWorkspace.SemanticsAsync([.. classes.Select(each => (each.Key, each.Value))], "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n");
        var semantics = payload.Modules.Single(each => each.Module.Fragment.TrimStart('#') == module);
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, module + ".cls"));
        var context = new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, classes[module]), semantics);
        return [.. ModuleAnalyzerHost.Run(Analyzers(), context, AnalysisPhase.All, NullLogger.Instance)];
    }

    private static IEnumerable<IModuleAnalyzer> Analyzers()
    {
        var options = Options.Create(new RDCore.Diagnostics.DiagnosticsOptions());
        return typeof(RDCore.Diagnostics.CoreDiagnosticsApp).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IModuleAnalyzer).IsAssignableFrom(type))
            .Select(type => (IModuleAnalyzer)(type.GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Single().GetParameters() is not [var parameter] ? Activator.CreateInstance(type, nonPublic: true)!
                : Activator.CreateInstance(type, parameter.ParameterType.IsInstanceOfType(options) ? options : RDCore.Diagnostics.CoreAnnotations.Catalogue)!));
    }
}
