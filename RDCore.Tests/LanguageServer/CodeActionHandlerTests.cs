using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The code actions of a range of a document: the renames that fix its naming diagnostics, and a rename of each name it declares.
/// </summary>
[TestClass]
public sealed class CodeActionHandlerTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-codeaction-ws");

    private const string Program = "10 Dim strName As String\r\n20 Dim x As Long\r\n30 strName = \"a\"\r\n40 Debug.Print strName, x\r\n";

    // a module the shell has loaded: its statements can be extracted, which the shell's own program's cannot.
    private const string Module = "Attribute VB_Name = \"Module1\"\r\nPublic Sub Main()\r\n    Dim strName As String\r\n    Dim x As Long\r\n    strName = \"a\"\r\n    Debug.Print strName, x\r\nEnd Sub\r\n";

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private System.IO.Abstractions.TestingHelpers.MockFileSystem _fileSystem = new();
    private RDCore.SDK.Server.Services.IPlatformClientCapabilitiesService _capabilities = Substitute.For<RDCore.SDK.Server.Services.IPlatformClientCapabilitiesService>();

    // what the client said it can do, as it initialized; none, a client that takes neither documentChanges nor change annotations.
    private ClientCapabilities? _client;

    // the project of the workspace, which a fix that changes it is offered against, and the libraries it can reference.
    private readonly IProjectFileService _projectFiles = Substitute.For<IProjectFileService>();
    private readonly ILibrarySource _libraries = new InMemoryLibrarySource(new LibraryDescription
    {
        Name = "Excel",
        Origin = new LibraryOrigin { Guid = "{00020813-0000-0000-C000-000000000046}", Version = "1.9" },
    });

    public CodeActionHandlerTests()
        => Hold(new WorkspaceDocument("Main.rdc", Root, Program, version: 2), new WorkspaceDocument("Module1.bas", Root, Module, version: 1));

    // the documents of the workspace: the program and a module, or the modules a test holds instead.
    private void Hold(params WorkspaceDocument[] documents)
    {
        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns(documents);
        // the client has them open, so their edits name the version it has.
        _documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var document in documents)
        {
            var uri = document.Id.Uri.ToUri();
            _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(document))));
        }

        // an extraction offered with its edit is verified on its text, parsed again.
        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));
    }

    private CodeActionHandler Sut()
    {
        var handler = Handler();
        if (_client is not null)
        {
            ((IRegistration<CodeActionRegistrationOptions, CodeActionCapability>)handler)
                .GetRegistrationOptions(new CodeActionCapability(), _client);
        }

        return handler;
    }

    private CodeActionHandler Handler()
    {
        var rename = Rename();
        return new CodeActionHandler(rename, _documents, _fileSystem,
            new ExtractMethodService(rename, _parsing, AppOptions(), NoEditorDiagnostics.Service()),
            new MoveMemberService(rename, _parsing), _capabilities, new OmniSharp.Extensions.LanguageServer.Protocol.Serialization.LspSerializer(), _projectFiles,
            _libraries, closerToUsage: new MoveCloserToUsageService(rename), parameterReorder: new ParameterReorderService(rename));
    }

    private static IOptions<SdkAppOptions> AppOptions()
        => Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });

    private RenameService Rename()
    {
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
                .ProvideSymbols()]);
        return new RenameService(_documents, _parsing, OneProject.Composer(_documents, _parsing, libraries, AppOptions()), libraries, AppOptions(),
            NullLogger<RenameService>.Instance, OneProject.Registry());
    }

    private static DocumentUri Document => DocumentUri.From(Path.Combine(Root, "Main.rdc"));

    private static Diagnostic Finding(Range range, params string[] suggestions) => new()
    {
        Range = range,
        Code = "RDC01002",
        Source = "RDCore",
        Message = "Hungarian",
        Data = new DiagnosticFixes { Rename = new RenameFix { Suggestions = suggestions } }.ToData(),
    };

    private Task<List<CodeAction>> ActionsAsync(Range range, CodeActionKind[]? only = null, params Diagnostic[] diagnostics)
        => ActionsAsync(Document, range, only, diagnostics);

    private async Task<List<CodeAction>> ActionsAsync(DocumentUri document, Range range, CodeActionKind[]? only, params Diagnostic[] diagnostics)
    {
        var culture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try
        {
            var answer = await Sut().Handle(new CodeActionParams
            {
                TextDocument = new TextDocumentIdentifier(document),
                Range = range,
                Context = new CodeActionContext
                {
                    Diagnostics = new Container<Diagnostic>(diagnostics),
                    Only = only is null ? null : new Container<CodeActionKind>(only),
                },
            }, CancellationToken.None);
            return [.. answer!.Select(item => item.CodeAction!)];
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }

    // a client that said it takes a change of a list of its settings (rdcore/settings/listValue), as the shell does.
    private void ClientTakesListChanges()
    {
        var capabilities = new RDCore.SDK.Server.Services.PlatformClientCapabilitiesService();
        capabilities.Record(new RDCore.SDK.Platform.Protocol.PlatformInitializeParams
        {
            Expected = new RDCore.SDK.Client.CorePlatformClientCapabilities
            {
                LanguageServer = new RDCore.SDK.Client.LanguageServerCapabilities { ListSettingValue = new RDCore.SDK.Client.ListSettingValue(true) },
            },
        });
        _capabilities = capabilities;
    }

    // the client asks for the actions of a folder whose project file was refused, too: the folder is still the workspace's.
    [TestMethod]
    [DataRow(".rdproj", 0, DisplayName = "its project file leads to another machine")]
    [DataRow("Other.txt", 1, DisplayName = "it has no project file")]
    public async Task AVisualBasic6Project_IsOfferedToBeImported_UnlessItsFolderHasAProjectFile_WhichIsNotFollowed(string link, int offered)
    {
        var files = new RDCore.Tests.Workspace.GuardedFileSystem((Path.Combine(Root, link), @"\\host.example\share\Linked"));
        files.AddFile(Path.Combine(Root, "App.vbp"), new("Name=\"App\"\r\n"));
        files.StartNoting();
        _fileSystem = files;

        var actions = await ActionsAsync(new Range(0, 0, 0, 0));

        Assert.AreEqual(offered, actions.Count(action => action.Kind == CodeActionHandler.SourceImportProject));
        files.AssertNothingLeft();
    }

    private static Diagnostic Coded(string code, Range range) => new() { Range = range, Code = code, Source = "RDCore", Message = code };

    [TestMethod]
    public async Task ACodeOfTheDiagnosticsOfTheRange_IsOfferedTheActionsThatDisableIt_InEveryWorkspace_ThenInThisWorkspace_Once()
    {
        ClientTakesListChanges();
        var first = Coded("RDC01002", new Range(0, 7, 0, 14));
        var second = Coded("RDC01002", new Range(3, 15, 3, 22));

        var actions = await ActionsAsync(new Range(0, 0, 3, 22), [CodeActionKind.QuickFix], first, second);

        Assert.HasCount(2, actions);
        CollectionAssert.AreEqual(new[] { "Disable RDC01002 in every workspace", "Disable RDC01002 in this workspace" }, actions.Select(action => action.Title).ToArray());
        var scopes = new[] { RDCore.SDK.Platform.Protocol.SettingScope.Platform, RDCore.SDK.Platform.Protocol.SettingScope.Workspace };
        for (var index = 0; index < actions.Count; index++)
        {
            var action = actions[index];
            Assert.AreEqual(CodeActionKind.QuickFix, action.Kind);
            CollectionAssert.AreEqual(new[] { first, second }, action.Diagnostics!.ToArray());
            Assert.AreEqual(ListSettingValueCommand.CommandName, action.Command!.Name);
            var change = (Newtonsoft.Json.Linq.JObject)action.Command.Arguments!.Single();
            Assert.AreEqual("Analysis.DisabledDiagnostics", (string?)change["key"]);
            Assert.AreEqual("RDC01002", (string?)change["value"]);
            Assert.AreEqual((int)scopes[index], (int?)change["scope"]);
            Assert.IsFalse((bool?)change["remove"]);
        }
    }

    // the document of a form is not code: its findings are allowed or disabled, and no refactoring is offered there.
    [TestMethod]
    public async Task AFindingInTheDocumentOfAForm_IsOfferedTheSettingsThatQuietenIt()
    {
        ClientTakesListChanges();
        var finding = Coded("RDC01001", new Range(0, 7, 0, 14)) with
        {
            Data = new DiagnosticFixes { Setting = new SettingFix { Title = "Allow", Key = "Diagnostics.MeaningfulNames.AllowedNames", Value = "Command1" } }.ToData(),
        };

        var actions = await ActionsAsync(DocumentUri.From(Path.Combine(Root, "Board.xaml")), new Range(0, 7, 0, 14), null, finding);

        CollectionAssert.AreEqual(new[] { "Allow", "Disable RDC01001 in every workspace", "Disable RDC01001 in this workspace" },
            actions.Select(action => action.Title).ToArray());
        CollectionAssert.Contains(CodeActionHandler.Selector.Select(filter => filter.Pattern).ToArray(), "**/*.xaml", "a client asks for them there");
    }

    [TestMethod]
    [DataRow("VBC00013", DisplayName = "a compile error")]
    [DataRow("VBR00013", DisplayName = "a run-time error")]
    [DataRow("VBA01004", DisplayName = "an error the program raises")]
    public async Task ACodeOfTheLanguagesOwnErrors_IsNotOfferedTheActionThatDisablesIt(string code)
    {
        ClientTakesListChanges();

        Assert.IsEmpty(await ActionsAsync(new Range(0, 7, 0, 14), [CodeActionKind.QuickFix], Coded(code, new Range(0, 7, 0, 14))));
    }

    // a diagnostic of a name, whose fix adds the name to the names a rule allows. The code is one that cannot be disabled, so that its only action is the
    // fix's.
    private static Diagnostic Allowing(string name, Range range) => Coded("VBC00013", range) with
    {
        Data = new RDCore.SDK.Extensibility.Diagnostics.DiagnosticFixes
        {
            Setting = new RDCore.SDK.Extensibility.Diagnostics.SettingFix { Title = $"Allow {name}", Key = "Diagnostics.Rule.AllowedNames", Value = name },
        }.ToData(),
    };

    [TestMethod]
    public async Task AFixThatAddsAnItemToASetting_IsOfferedAsTheCommandThatAsksTheClientToAddItToTheUsersList()
    {
        ClientTakesListChanges();
        var diagnostic = Allowing("x", new Range(1, 7, 1, 8));

        var action = Assert.ContainsSingle(await ActionsAsync(new Range(1, 7, 1, 8), [CodeActionKind.QuickFix], diagnostic));

        Assert.AreEqual("Allow x", action.Title);
        Assert.AreEqual(CodeActionKind.QuickFix, action.Kind);
        CollectionAssert.AreEqual(new[] { diagnostic }, action.Diagnostics!.ToArray());
        Assert.AreEqual(ListSettingValueCommand.CommandName, action.Command!.Name);
        var change = (Newtonsoft.Json.Linq.JObject)action.Command.Arguments!.Single();
        Assert.AreEqual("Diagnostics.Rule.AllowedNames", (string?)change["key"]);
        Assert.AreEqual("x", (string?)change["value"]);
        Assert.AreEqual((int)RDCore.SDK.Platform.Protocol.SettingScope.Platform, (int?)change["scope"]);
        Assert.IsFalse((bool?)change["remove"]);
    }

    [TestMethod]
    public async Task AClientThatDoesNotTakeAChangeOfItsSettings_IsNotOfferedAFixThatAddsAnItemToASetting()
        => Assert.IsEmpty(await ActionsAsync(new Range(1, 7, 1, 8), [CodeActionKind.QuickFix], Allowing("x", new Range(1, 7, 1, 8))));

    [TestMethod]
    public async Task AClientThatDoesNotTakeAChangeOfItsSettings_IsNotOfferedTheActionThatDisablesACode()
        => Assert.IsEmpty(await ActionsAsync(new Range(0, 7, 0, 14), [CodeActionKind.QuickFix], Coded("RDC01002", new Range(0, 7, 0, 14))));

    [TestMethod]
    public async Task ADiagnosticFixedByARename_IsOfferedTheRenameToEachSuggestion_AndToANameTheUserChooses()
    {
        var diagnostic = Finding(new Range(0, 7, 0, 14), "Name");

        var actions = await ActionsAsync(new Range(0, 7, 0, 14), [CodeActionKind.QuickFix], diagnostic);

        Assert.HasCount(2, actions);
        Assert.AreEqual("Rename 'strName' to 'Name'", actions[0].Title);
        Assert.IsTrue(actions[0].IsPreferred);
        // a client that has not said it takes documentChanges is sent changes (RefactoringWireTests has both).
        var edits = actions[0].Edit!.Changes!.Single().Value.Select(edit => edit.Range).ToArray();
        CollectionAssert.AreEqual(new[] { new Range(0, 7, 0, 14), new Range(2, 3, 2, 10), new Range(3, 15, 3, 22) }, edits);

        Assert.AreEqual("Rename 'strName'…", actions[1].Title);
        Assert.AreEqual(RefactoringCommands.Rename, actions[1].Command!.Name);
        Assert.AreEqual(Document.ToString(), actions[1].Command!.Arguments![0].ToString());
        Assert.AreEqual(diagnostic, actions[1].Diagnostics!.Single());
    }

    // a finding of RDC00115 in the shell's program, fixed by two edits of it: the declaration of a local, or the parameter passed ByRef.
    private static Diagnostic FixedByEdits(int? version, bool firstChangesBehavior = false) => new()
    {
        Range = new Range(2, 3, 2, 10),
        Code = "RDC00115",
        Source = "RDCore",
        Message = "Implicit result local",
        Data = new DiagnosticFixes
        {
            Edits =
            [
                new EditFix
                {
                    Title = "Declare a local",
                    Edits = [new TextEdit { Range = new Range(1, 0, 1, 0), NewText = "15 Dim result As Long\r\n" }, new TextEdit { Range = new Range(2, 3, 2, 10), NewText = "result" }],
                    ChangesBehavior = firstChangesBehavior,
                    Version = version,
                },
                new EditFix { Title = "Pass it ByRef", Edits = [new TextEdit { Range = new Range(2, 3, 2, 10), NewText = "x" }], ChangesBehavior = true, Version = version },
            ],
        }.ToData(),
    };

    [TestMethod]
    public async Task ADiagnosticFixedByEdits_IsOfferedEachFix_BestFirst_AsTheAnalyzerMadeIt()
    {
        var diagnostic = FixedByEdits(version: 2);

        var actions = await ActionsAsync(new Range(2, 3, 2, 10), [CodeActionKind.QuickFix], diagnostic);

        CollectionAssert.AreEqual(new[] { "Declare a local", "Pass it ByRef" }, actions.Select(action => action.Title).ToArray());
        CollectionAssert.AreEqual(new bool[] { true, false }, actions.Select(action => action.IsPreferred).ToArray(), "only the first is preferred");
        Assert.IsTrue(actions.All(action => action.Diagnostics!.Single() == diagnostic));
        // a client that has not said it takes documentChanges is sent changes.
        var (document, changes) = actions[0].Edit!.Changes!.Single();
        Assert.AreEqual(Document, document);
        CollectionAssert.AreEqual(new[] { (new Range(1, 0, 1, 0), "15 Dim result As Long\r\n"), (new Range(2, 3, 2, 10), "result") },
            changes.Select(edit => (edit.Range, edit.NewText)).ToArray());
    }

    // MS-VBAL §3.4: a fix deletes or rewrites code of the module as the editor reads it, and a module the program reads from its live lines has code the
    // editor's reading does not: no edit fix is offered on it, and the same text read as written is offered them as ever.
    [TestMethod]
    [DataRow(true, DisplayName = "read from its live lines: no edit fix")]
    [DataRow(false, DisplayName = "read as written: the edit fixes are offered")]
    public async Task ADiagnosticFixedByEdits_IsOfferedEdits_UnlessTheProgramReadsTheModuleFromItsLiveLines(bool fromLiveLines)
    {
        var uri = HoldASplitModule(fromLiveLines);

        var actions = await ActionsAsync(uri, new Range(2, 3, 2, 10), [CodeActionKind.QuickFix], FixedByEdits(version: 1));

        Assert.AreEqual(fromLiveLines ? 0 : 2, actions.Count(action => action.Edit is not null));
    }

    // no refactoring is offered on such a module, and none is computed: the choke point of its refactorings would refuse the request and fail the whole list.
    [TestMethod]
    public async Task ARefactoringsAsked_OnAModuleTheProgramReadsFromItsLiveLines_AreNotOffered_AndTheListIsAnswered()
    {
        var uri = HoldASplitModule(fromLiveLines: true);

        var actions = await ActionsAsync(uri, new Range(2, 3, 2, 10), [CodeActionKind.Refactor, CodeActionKind.Source]);

        Assert.IsEmpty(actions.Where(action => action.Kind.ToString().StartsWith("refactor", StringComparison.Ordinal)));
    }



    // the edit of the refactoring is made when the client resolves the action, which stays the quick fix it was offered as.
    [TestMethod]
    public async Task ARefactoringThatFixesADiagnostic_OfferedAsAQuickFix_IsResolvedAsOne()
    {
        _client = new ClientCapabilities
        {
            TextDocument = new TextDocumentClientCapabilities
            {
                CodeAction = new CodeActionCapability
                {
                    DataSupport = true, ResolveSupport = new CodeActionCapabilityResolveSupportOptions { Properties = new Container<string>("edit") },
                },
            },
            Workspace = new WorkspaceClientCapabilities { WorkspaceEdit = new WorkspaceEditCapability { DocumentChanges = true } },
        };
        var range = new Range(2, 0, 6, 0);
        var diagnostic = new Diagnostic
        {
            Range = range, Code = "RDC00000", Source = "RDCore", Message = "Too long",
            Data = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.ExtractMethod } }.ToData(),
        };
        var title = ExtractMethodService.Title(RefactoringKinds.ExtractMethod);

        var offered = (await ActionsAsync(DocumentUri.From(Path.Combine(Root, "Module1.bas")), range, [CodeActionKind.QuickFix], diagnostic)).Single(action => action.Title == title);
        var resolved = await Sut().Handle(offered, CancellationToken.None);

        Assert.IsNull(offered.Edit, "premise: the edit is made when the action is resolved");
        Assert.AreEqual(CodeActionKind.QuickFix, resolved.Kind);
        Assert.IsNotNull(resolved.Edit);
    }

    // MS-VBAL §3.4: a refactoring is not a fix on a module the program reads from its live lines, whichever kinds the client asks for: the statements after the
    // block that is split are extractable, and the one fix the finding has is not offered.
    [TestMethod]
    public async Task ADiagnosticFixedByARefactoring_IsNoQuickFix_OnAModuleTheProgramReadsFromItsLiveLines()
    {
        var uri = HoldASplitModule(fromLiveLines: true, "Attribute VB_Name = \"Split\"\r\nPublic Sub Main()\r\n    Dim a As Long\r\n    Dim b As Long\r\n#If C Then\r\n    If a = 1 Then\r\n#Else\r\n"
            + "    If a = 2 Then\r\n#End If\r\n        a = 3\r\n    End If\r\n    b = a + 1\r\n    Debug.Print b\r\nEnd Sub\r\n");
        var range = new Range(11, 0, 13, 0);
        var diagnostic = new Diagnostic
        {
            Range = range, Code = "RDC00000", Source = "RDCore", Message = "Too long",
            Data = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.ExtractMethod } }.ToData(),
        };

        var asked = await ActionsAsync(uri, range, [CodeActionKind.QuickFix], diagnostic);
        var everything = await ActionsAsync(uri, range, null, diagnostic);

        Assert.IsEmpty(asked.Where(action => action.Title == ExtractMethodService.Title(RefactoringKinds.ExtractMethod)));
        Assert.IsEmpty(everything.Where(action => action.Title == ExtractMethodService.Title(RefactoringKinds.ExtractMethod)));
    }

    // the module of a document the editor reads as written, and the program from its live lines when asked to.
    private DocumentUri HoldASplitModule(bool fromLiveLines, string? text = null)
    {
        var split = text ?? "Attribute VB_Name = \"Split\"\r\nPublic Sub Main()\r\n    Dim a As Long\r\n#If C Then\r\n    If a = 1 Then\r\n#Else\r\n"
            + "    If a = 2 Then\r\n#End If\r\n        a = 3\r\n    End If\r\nEnd Sub\r\n";
        var document = new WorkspaceDocument("Split.bas", Root, split, version: 1);
        Hold(document);
        var uri = document.Id.Uri.ToUri();
        var parser = new ModuleParser();
        var first = parser.Parse(uri, split);
        var dead = RDCore.Tests.Symbols.TestDeadBranches.HoldingLine(first, split, "If a = 1 Then");
        var chosen = RDCore.Symbols.LiveParse.Of(first, split, dead, text => parser.Parse(uri, text));
        Assert.IsNotNull(chosen.First);
        _parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(fromLiveLines ? chosen : first));
        return DocumentUri.From(Path.Combine(Root, "Split.bas"));
    }

    private Diagnostic FixedByTheProject(string library, params RDCoreReference[] references)
    {
        _projectFiles.Project.Returns(new ProjectFile(Root, new RDCoreProject { References = references, Modules = [new RDCoreModule { RelativeUri = "Main.rdc" }] }));
        return new Diagnostic
        {
            Range = new Range(0, 0, 0, 2),
            Code = "RDC01007",
            Source = "RDCore",
            Message = "host library not referenced",
            Data = new DiagnosticFixes
            {
                Project = new ProjectFix { Title = $"Reference the {library} library", Changes = [ProjectChange.AddReference(library)] },
            }.ToData(),
        };
    }

    [TestMethod]
    public async Task ADiagnosticFixedByAChangeOfTheProject_IsOfferedTheCommandThatMakesIt()
    {
        var diagnostic = FixedByTheProject("Excel", new RDCoreReference { Name = "VBA" });

        var action = (await ActionsAsync(new Range(0, 0, 0, 2), [CodeActionKind.QuickFix], diagnostic)).Single();

        Assert.AreEqual("Reference the Excel library", action.Title);
        Assert.IsTrue(action.IsPreferred);
        Assert.IsNull(action.Edit);
        Assert.AreEqual(ServerCommands.ChangeProject, action.Command!.Name);
        Assert.AreEqual(Document.ToString(), (string?)action.Command.Arguments![0]);
        Assert.AreEqual(ProjectChange.AddReference("Excel"), action.Command.Arguments[1].ToObject<ProjectFix>()!.Changes.Single());
    }

    [TestMethod]
    [DataRow("Word", DisplayName = "a library the platform does not describe")]
    [DataRow("excel", DisplayName = "a library the project references already")]
    public async Task AChangeOfTheProjectThatCannotBeMade_OrChangesNothing_IsNotOffered(string library)
        => Assert.IsEmpty(await ActionsAsync(new Range(0, 0, 0, 2), [CodeActionKind.QuickFix],
            FixedByTheProject(library, new RDCoreReference { Name = "VBA" }, new RDCoreReference { Name = "Excel" })));

    private Diagnostic FixedByTheProjectInTwoWays(string replacement)
    {
        _projectFiles.Project.Returns(new ProjectFile(Root, new RDCoreProject { References = [new RDCoreReference { Name = "Exel" }], Modules = [new RDCoreModule { RelativeUri = "Main.rdc" }] }));
        return new Diagnostic
        {
            Range = new Range(0, 0, 0, 2),
            Code = "RDC31004",
            Source = "RDCore",
            Message = "library not loaded",
            Data = new DiagnosticFixes
            {
                Project = new ProjectFix { Title = $"Use {replacement}", Changes = [ProjectChange.ReplaceReference("Exel", replacement)] },
                ProjectAlternatives = [new ProjectFix { Title = "Remove the reference to Exel", Changes = [ProjectChange.RemoveReference("Exel")], ChangesBehavior = true }],
            }.ToData(),
        };
    }

    [TestMethod]
    public async Task TheAlternativeChangesOfTheProject_AreOfferedAfterTheFirst_AndOnlyTheFirstIsPreferred()
    {
        var actions = await ActionsAsync(new Range(0, 0, 0, 2), [CodeActionKind.QuickFix], FixedByTheProjectInTwoWays("Excel"));

        CollectionAssert.AreEqual(new[] { "Use Excel", "Remove the reference to Exel" }, actions.Select(action => action.Title).ToArray());
        CollectionAssert.AreEqual(new bool[] { true, false }, actions.Select(action => action.IsPreferred).ToArray());
        Assert.AreEqual(ProjectChange.ReplaceReference("Exel", "Excel"), actions[0].Command!.Arguments![1].ToObject<ProjectFix>()!.Changes.Single());
        Assert.AreEqual(ProjectChange.RemoveReference("Exel"), actions[1].Command!.Arguments![1].ToObject<ProjectFix>()!.Changes.Single());
    }

    [TestMethod]
    public void TheRegistration_SelectsTheProjectFile_AsWellAsTheModules()
    {
        var options = ((IRegistration<CodeActionRegistrationOptions, CodeActionCapability>)Handler()).GetRegistrationOptions(new CodeActionCapability(), new ClientCapabilities());

        var patterns = options.DocumentSelector!.Select(filter => filter.Pattern).ToArray();
        CollectionAssert.Contains(patterns, "**/" + ProjectFile.FileName);
        CollectionAssert.Contains(patterns, "**/*.bas");
        Assert.AreEqual(".rdproj", ProjectFile.FileName);
    }

    [TestMethod]
    public async Task TheFixesOfTheProject_AreOfferedOnTheProjectFile_ThoughNoModuleIsOpenInIt()
    {
        var diagnostic = FixedByTheProjectInTwoWays("Excel");
        var projectFile = DocumentUri.From(Path.Combine(Root, ProjectFile.FileName));
        _documents.TryGetDocument(projectFile.ToUri(), out Arg.Any<WorkspaceDocument>()).Returns(false);

        var actions = await ActionsAsync(projectFile, new Range(0, 0, 0, 2), [CodeActionKind.QuickFix], diagnostic);

        CollectionAssert.AreEqual(new[] { "Use Excel", "Remove the reference to Exel" }, actions.Select(action => action.Title).ToArray());
        Assert.AreEqual(projectFile.ToString(), (string?)actions[0].Command!.Arguments![0]);
    }

    [TestMethod]
    public async Task AnAlternativeChangeOfTheProject_IsOffered_WhenTheFirstCannotBeMade_AndIsNotPreferredThen()
    {
        var actions = await ActionsAsync(new Range(0, 0, 0, 2), [CodeActionKind.QuickFix], FixedByTheProjectInTwoWays("Word"));

        var action = actions.Single();
        Assert.AreEqual("Remove the reference to Exel", action.Title);
        Assert.IsFalse(action.IsPreferred);
    }

    [TestMethod]
    public async Task AFirstFixThatChangesWhatTheCodeDoes_IsNotPreferred()
    {
        var actions = await ActionsAsync(new Range(2, 3, 2, 10), [CodeActionKind.QuickFix], FixedByEdits(version: 2, firstChangesBehavior: true));

        CollectionAssert.AreEqual(new bool[] { false, false }, actions.Select(action => action.IsPreferred).ToArray());
    }

    [TestMethod]
    [DataRow(1, DisplayName = "made of an earlier version")]
    [DataRow(null, DisplayName = "of a version that is not known")]
    public async Task EditFixesOfAnotherVersionOfTheDocument_AreNotOffered(int? version)
        => Assert.IsEmpty(await ActionsAsync(new Range(2, 3, 2, 10), [CodeActionKind.QuickFix], FixedByEdits(version)));

    [TestMethod]
    public async Task EditFixes_AreSentWithTheVersionTheyAreOf_ToAClientThatTakesIt()
    {
        _client = new ClientCapabilities { Workspace = new WorkspaceClientCapabilities { WorkspaceEdit = new WorkspaceEditCapability { DocumentChanges = true } } };

        var action = (await ActionsAsync(new Range(2, 3, 2, 10), [CodeActionKind.QuickFix], FixedByEdits(version: 2)))[0];

        var edit = action.Edit!.DocumentChanges!.Single().TextDocumentEdit!;
        Assert.AreEqual(Document, edit.TextDocument.Uri);
        Assert.AreEqual(2, edit.TextDocument.Version);
    }

    [TestMethod]
    public async Task ASuggestionThatCannotBeMade_IsNotOffered()
    {
        var actions = await ActionsAsync(new Range(0, 7, 0, 14), [CodeActionKind.QuickFix], Finding(new Range(0, 7, 0, 14), "x"));

        CollectionAssert.AreEqual(new[] { "Rename 'strName'…" }, actions.Select(action => action.Title).ToArray(), "x is declared already");
    }

    [TestMethod]
    public async Task EachNameARangeDeclares_IsOfferedARename()
    {
        var actions = await ActionsAsync(new Range(0, 0, 3, 0));

        CollectionAssert.AreEqual(new[] { "Rename 'strName'…", "Rename 'x'…" }, actions.Select(action => action.Title).ToArray());
        Assert.IsTrue(actions.All(action => action.Kind == CodeActionHandler.RefactorRename));
    }

    [TestMethod]
    public async Task AtAPosition_TheNameThere_IsOfferedARename()
    {
        var actions = await ActionsAsync(new Range(3, 24, 3, 24));

        CollectionAssert.AreEqual(new[] { "Rename 'x'…" }, actions.Select(action => action.Title).ToArray());
    }

    [TestMethod]
    public async Task AVariableOfAProcedure_IsOfferedTheMoveOfItsDeclaration_ToItsFirstUse()
    {
        var document = DocumentUri.From(Path.Combine(Root, "Module1.bas"));

        var actions = await ActionsAsync(document, new Range(3, 8, 3, 8), [CodeActionHandler.RefactorMoveCloserToUsage]);

        var action = actions.Single();
        Assert.AreEqual("Move 'x' closer to its usage", action.Title);
        var edits = action.Edit!.Changes!.Single().Value.Select(edit => (edit.Range, edit.NewText)).ToArray();
        CollectionAssert.AreEqual(new[] { (new Range(3, 0, 4, 0), string.Empty), (new Range(5, 0, 5, 0), "    Dim x As Long\r\n") }, edits);
    }

    [TestMethod]
    public async Task AClientThatAsksForQuickFixesOnly_IsNotOfferedTheRefactorings()
        => Assert.IsEmpty(await ActionsAsync(new Range(0, 0, 3, 0), [CodeActionKind.QuickFix]));

    [TestMethod]
    public async Task TheShell_IsOfferedTheFixesAndTheRenamesOfARange_AndNotItsExtraction()
    {
        var document = DocumentUri.From(Path.Combine(Root, "Module1.bas"));
        var diagnostic = Finding(new Range(2, 8, 2, 15), "Name");
        var range = new Range(2, 0, 6, 0);

        var everything = await ActionsAsync(document, range, null, diagnostic);
        var shell = await ActionsAsync(document, range, RDCore.CLI.App.Repl.ReplPlatformClient.CodeActionKinds, diagnostic);

        Assert.IsTrue(everything.Any(action => action.Kind == CodeActionHandler.RefactorExtractMethod), "a client that asks for no kind is offered the extraction");
        CollectionAssert.AreEqual(
            everything.Where(action => action.Kind == CodeActionKind.QuickFix || action.Kind == CodeActionHandler.RefactorRename).Select(action => action.Title).ToArray(),
            shell.Select(action => action.Title).ToArray());
        Assert.IsTrue(shell.Any(action => action.Kind == CodeActionKind.QuickFix), "the fix of the diagnostic");
        Assert.IsTrue(shell.Any(action => action.Kind == CodeActionHandler.RefactorRename), "the rename of the name the range declares");
    }

    // a member called late-bound: nothing says what o holds; the code says w holds a Widget.
    private const string Widget = "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"Widget\"\r\nPublic Sub Spin()\r\nEnd Sub\r\n";
    private const string Caller = "Attribute VB_Name = \"Module1\"\r\nPublic Sub Bar(ByVal o As Object)\r\n    o.Spin\r\n    Dim w As Object\r\n    Set w = New Widget\r\n    w.Spin\r\nEnd Sub\r\n";

    [TestMethod]
    [DataRow(false, DisplayName = "a client that can't ask its user")]
    [DataRow(true, DisplayName = "a client that takes change annotations")]
    public async Task ARenameFixWithLateBoundEdits_IsOfferedAsAnEdit_OnlyToAClientThatAsksItsUser(bool annotations)
    {
        Hold(new WorkspaceDocument("Widget.cls", Root, Widget, version: 1), new WorkspaceDocument("Module1.bas", Root, Caller, version: 1));
        _client = annotations
            ? new ClientCapabilities
            {
                Workspace = new WorkspaceClientCapabilities
                {
                    WorkspaceEdit = new WorkspaceEditCapability { DocumentChanges = true, ChangeAnnotationSupport = new WorkspaceEditSupportCapabilitiesChangeAnnotationSupport() },
                },
            }
            : null;
        var name = new Range(5, 11, 5, 15);

        var actions = await ActionsAsync(DocumentUri.From(Path.Combine(Root, "Widget.cls")), name, [CodeActionKind.QuickFix], Finding(name, "Turn"));

        var titles = actions.Select(action => action.Title).ToArray();
        CollectionAssert.AreEqual(annotations ? new[] { "Rename 'Spin' to 'Turn'", "Rename 'Spin'…" } : new[] { "Rename 'Spin'…" }, titles,
            "an edit without the late-bound calls would leave o.Spin and w.Spin calling a member Widget no longer has");
    }

    // a client asks for the fixes of a finding as quick fixes, and one that asks for the refactorings only is offered the same action under its own kind: once, for
    // the range of the diagnostic, whichever it asks.
    [TestMethod]
    [DataRow("quickfix", "quickfix", DisplayName = "asked for the fixes")]
    [DataRow(null, "quickfix", DisplayName = "asked for everything")]
    [DataRow("refactor", RefactoringKinds.ExtractMethod, DisplayName = "asked for the refactorings")]
    public async Task ADiagnosticFixedByARefactoring_IsOfferedTheRefactoring_ForItsRange_Once(string? asked, string kind)
    {
        var document = DocumentUri.From(Path.Combine(Root, "Module1.bas"));
        var range = new Range(2, 0, 6, 0);
        var diagnostic = new Diagnostic
        {
            Range = range,
            Code = "RDC00000",
            Source = "RDCore",
            Message = "Too long",
            Data = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.ExtractMethod } }.ToData(),
        };
        CodeActionKind[]? only = asked is null ? null : [new CodeActionKind(asked)];
        var title = ExtractMethodService.Title(RefactoringKinds.ExtractMethod);

        var atAPosition = await ActionsAsync(document, new Range(1, 0, 1, 0), only, diagnostic);
        var forTheRange = await ActionsAsync(document, range, only, diagnostic);

        var extraction = atAPosition.Single(action => action.Title == title);
        Assert.AreEqual(kind, extraction.Kind.ToString());
        Assert.AreEqual(diagnostic, extraction.Diagnostics!.Single());
        Assert.IsNotNull(extraction.Edit, "a client with no dialog is sent the edit");
        Assert.ContainsSingle(forTheRange.Where(action => action.Title == title), "the selection is the range of the diagnostic");
    }

    // the same for the conversion of a GoSub routine, which fixes a finding of its own.
    [TestMethod]
    [DataRow("quickfix", "quickfix", DisplayName = "asked for the fixes")]
    [DataRow(null, "quickfix", DisplayName = "asked for everything")]
    [DataRow("refactor", RefactoringKinds.ConvertGoSub, DisplayName = "asked for the refactorings")]
    public async Task ADiagnosticFixedByTheConversionOfAGoSub_IsOfferedTheConversion_Once(string? asked, string kind)
    {
        const string text = "Attribute VB_Name = \"Gosub\"\r\nPublic Sub Run(ByVal n As Long)\r\n    Dim total As Long\r\n    total = n\r\n    GoSub Twice\r\n    Debug.Print total\r\n    Exit Sub\r\nTwice:\r\n    total = total * 2\r\n    Return\r\nEnd Sub\r\n";
        Hold(new WorkspaceDocument("Gosub.bas", Root, text, version: 1));
        var document = DocumentUri.From(Path.Combine(Root, "Gosub.bas"));
        var range = new Range(7, 0, 7, 6);
        var diagnostic = new Diagnostic
        {
            Range = range,
            Code = "RDC00000",
            Source = "RDCore",
            Message = "GoSub",
            Data = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.ConvertGoSub } }.ToData(),
        };
        CodeActionKind[]? only = asked is null ? null : [new CodeActionKind(asked)];
        var title = ExtractMethodService.Title(RefactoringKinds.ConvertGoSub);

        var actions = await ActionsAsync(document, new Range(2, 0, 2, 0), only, diagnostic);

        var conversion = Assert.ContainsSingle(actions.Where(action => action.Title == title));
        Assert.AreEqual(kind, conversion.Kind.ToString());
        Assert.AreEqual(diagnostic, conversion.Diagnostics!.Single());
    }

    [TestMethod]
    public async Task AParameterThatIsNotUsed_IsOfferedItsRemoval_AsAPreferredFix_AndAParameterThatIsUsed_IsNot()
    {
        const string tools = "Attribute VB_Name = \"Tools\"\r\nPublic Sub Go(ByVal a As Long, ByVal b As Long)\r\n    Debug.Print a\r\nEnd Sub\r\nPublic Sub One()\r\n    Go 1, 2\r\nEnd Sub\r\n";
        Hold(new WorkspaceDocument("Tools.bas", Root, tools, version: 1));
        var document = DocumentUri.From(Path.Combine(Root, "Tools.bas"));
        var unused = new Diagnostic
        {
            Range = new Range(1, 37, 1, 38),
            Code = "RDC01013",
            Source = "RDCore",
            Message = "Not used",
            Data = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.RemoveParameter } }.ToData(),
        };

        var fixes = await ActionsAsync(document, unused.Range, null, unused);
        var atTheUsedOne = await ActionsAsync(document, new Range(1, 20, 1, 20), null);

        var fix = Assert.ContainsSingle(fixes.Where(action => action.Title == "Remove parameter 'b'"), "offered once, as the fix");
        Assert.AreEqual(CodeActionKind.QuickFix, fix.Kind);
        Assert.IsTrue(fix.IsPreferred);
        Assert.AreEqual(2, fix.Edit!.Changes!.Single().Value.Count(), "the declaration and the call");
        Assert.IsFalse(atTheUsedOne.Any(action => action.Kind == CodeActionHandler.RefactorRemoveParameter), "a client that shows no disabled action is offered none");
    }

    [TestMethod]
    public async Task AProcedureWithParameters_IsOfferedTheirReordering_AsACommand_ThatPutsThemInTheOrderAnswered()
    {
        const string tools = "Attribute VB_Name = \"Tools\"\r\nPublic Sub Go(ByVal a As Long, ByVal b As String)\r\nEnd Sub\r\nPublic Sub One()\r\n    Go 1, \"x\"\r\nEnd Sub\r\n";
        Hold(new WorkspaceDocument("Tools.bas", Root, tools, version: 1));
        var document = DocumentUri.From(Path.Combine(Root, "Tools.bas"));
        _capabilities.Expects(Arg.Any<Func<RDCore.SDK.Client.LanguageServerCapabilities, RDCore.SDK.Client.CorePlatformClientCapability>>()).Returns(true);

        var rename = Rename();
        var at = new RDCore.SDK.Model.Source.SourceRange(1, 12, 1, 12);

        var offered = await ActionsAsync(document, new Range(1, 12, 1, 12), null);
        var prepared = await new RefactorPrepareHandler(
            new ExtractMethodService(rename, _parsing, AppOptions(), NoEditorDiagnostics.Service()), _capabilities,
            parameterReorder: new ParameterReorderService(rename)).Handle(
            new RDCore.SDK.Platform.Protocol.RefactorPrepareRequest { Kind = RefactoringKinds.ReorderParameters, Uri = document.ToUri(), Range = at }, CancellationToken.None);
        var applied = await new RefactorApplyHandler(
            new ExtractMethodService(rename, _parsing, AppOptions(), NoEditorDiagnostics.Service()), _capabilities,
            parameterReorder: new ParameterReorderService(rename)).Handle(
            new RDCore.SDK.Platform.Protocol.RefactorApplyRequest
            {
                Kind = RefactoringKinds.ReorderParameters,
                Uri = document.ToUri(),
                Range = at,
                Answers = [new() { Id = ParameterReorderService.ParametersChoice, Items = [new() { Id = "b" }, new() { Id = "a" }] }],
            }, CancellationToken.None);

        var reorder = Assert.ContainsSingle(offered.Where(action => action.Kind == CodeActionHandler.RefactorReorderParameters));
        Assert.AreEqual("Reorder the parameters of 'Go'", reorder.Title);
        Assert.AreEqual(RefactoringCommands.Refactor, reorder.Command!.Name);
        CollectionAssert.AreEqual(new[] { "ByVal a As Long", "ByVal b As String" }, prepared.Choices.Single().Items.Select(item => item.Label).ToArray());
        Assert.AreEqual(tools.Replace("(ByVal a As Long, ByVal b As String)", "(ByVal b As String, ByVal a As Long)").Replace("Go 1, \"x\"", "Go \"x\", 1"),
            DeclarationEdits.ApplyTo(tools, applied.Documents.Single().Edits));
    }

    [TestMethod]
    public async Task ARefactoringFixOfAKindThisServerDoesNotMake_IsNotOffered()
    {
        var document = DocumentUri.From(Path.Combine(Root, "Module1.bas"));
        var diagnostic = new Diagnostic
        {
            Range = new Range(2, 0, 6, 0),
            Message = "Unsorted",
            Data = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = "refactor.rewrite.unknown" } }.ToData(),
        };

        Assert.IsEmpty(await ActionsAsync(document, new Range(1, 0, 1, 0), [CodeActionKind.Refactor], diagnostic));
    }

    // the RDC00413 findings of a module of a program, as the diagnostics a client sends back with the range it asks the actions of; the workspace holds
    // every module of the program, so that its actions can be asked.
    private async Task<(DocumentUri Document, Diagnostic[] Findings)> CloserToUsageFindingsAsync(
        string name, string program, IReadOnlyList<(string Name, string Source)> classes, IReadOnlyList<(string Name, string Source)>? modules = null)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(classes, program, modules: modules);
        var model = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == name);
        var isClass = classes.Any(module => module.Name == name);
        var source = (isClass ? classes : modules!).Single(module => module.Name == name).Source;
        var file = $"{name}.{(isClass ? "cls" : "bas")}";
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, file));
        Hold([.. classes.Select(each => new WorkspaceDocument($"{each.Name}.cls", Root, each.Source, version: 1)),
            .. (modules ?? []).Select(each => new WorkspaceDocument($"{each.Name}.bas", Root, each.Source, version: 1)),
            new WorkspaceDocument("Program.bas", Root, program, version: 1)]);

        var findings = new RDCore.Diagnostics.Analyzers.MoveFieldCloserToUsageAnalyzer()
            .Analyze(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model));
        return (DocumentUri.From(Path.Combine(Root, file)), [.. findings.Select(finding => new Diagnostic
        {
            Range = new Range(finding.Range.Start.Line, finding.Range.Start.Character, finding.Range.End.Line, finding.Range.End.Character),
            Code = "RDC00413",
            Source = "RDCore",
            Message = finding.Message,
        })]);
    }

    // a client that shows an action it cannot take, disabled, with why.
    private void ClientShowsDisabledActions()
        => _client = new ClientCapabilities
        {
            TextDocument = new TextDocumentClientCapabilities { CodeAction = new CodeActionCapability { DisabledSupport = true } },
        };

    [TestMethod]
    public async Task APrivateVariableOfAModuleThatOneProcedureUses_IsOfferedItsMove_AtItsFinding()
    {
        (string, string) counter = ("Counter", ModuleWorkspace.StandardModule("Counter",
            "Private mCalls As Long", "Public Sub Note()", "    mCalls = mCalls + 1", "End Sub"));
        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Note", "End Sub");
        var (document, findings) = await CloserToUsageFindingsAsync("Counter", program, [], [counter]);
        var finding = findings.Single();

        var actions = await ActionsAsync(document, finding.Range, null, finding);

        var move = Assert.ContainsSingle(actions.Where(action => action.Kind == CodeActionHandler.RefactorMoveCloserToUsage));
        Assert.AreEqual("Move 'mCalls' closer to its usage", move.Title);
        var edits = move.Edit!.Changes!.Single().Value.Select(edit => (edit.Range, edit.NewText)).ToArray();
        CollectionAssert.AreEqual(new[] { (new Range(1, 0, 2, 0), string.Empty), (new Range(3, 0, 3, 0), "    Static mCalls As Long\r\n") }, edits,
            "Static, which keeps its value from one call to the next as the variable of the module did");
    }

    // a Static local of a member of a class has the extent of the object the member is called on, as the variable of the class did (RD-VBAL §5.4.3.1).
    [TestMethod]
    public async Task APrivateVariableOfAClassThatOneProcedureUses_IsOfferedItsMove_AtItsFinding_AsInAStandardModule()
    {
        (string, string) counter = ("Counter", ModuleWorkspace.ClassModule("Counter",
            "Private mCalls As Long", "Public Sub Note()", "    mCalls = mCalls + 1", "End Sub"));
        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Dim c As New Counter", "    c.Note", "End Sub");
        var (document, findings) = await CloserToUsageFindingsAsync("Counter", program, [counter]);
        var finding = findings.Single();

        var actions = await ActionsAsync(document, finding.Range, null, finding);

        var move = Assert.ContainsSingle(actions.Where(action => action.Kind == CodeActionHandler.RefactorMoveCloserToUsage));
        var edits = move.Edit!.Changes!.Single().Value.Select(edit => (edit.Range, edit.NewText)).ToArray();
        CollectionAssert.AreEqual(new[] { (new Range(5, 0, 6, 0), string.Empty), (new Range(7, 0, 7, 0), "    Static mCalls As Long\r\n") }, edits);
    }

    // a Public variable of a standard module goes into the procedure that uses it, of its module or of another: one edit of each document.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task APublicVariableOfAProgramsModule_IsOfferedItsMove_AtItsFinding_IntoTheProcedureThatUsesIt()
    {
        (string, string) globals = ("Globals", ModuleWorkspace.StandardModule("Globals",
            "Public gCount As Long", "Public gTotal As Long", "Public Sub Add()", "    gTotal = gTotal + 1", "End Sub"));
        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Tally", "    Add", "End Sub",
            "Public Sub Tally()", "    Globals.gCount = gCount + 1", "End Sub");
        var (document, findings) = await CloserToUsageFindingsAsync("Globals", program, [], [globals]);
        Assert.HasCount(2, findings, "gCount, which Program.Tally uses, and gTotal, which Add does");

        var moves = new List<CodeAction>();
        foreach (var finding in findings)
        {
            moves.Add((await ActionsAsync(document, finding.Range, null, finding))
                .Single(action => action.Kind == CodeActionHandler.RefactorMoveCloserToUsage));
        }

        var intoTally = moves[0].Edit!.Changes!.ToDictionary(change => Path.GetFileName(change.Key.GetFileSystemPath()),
            change => change.Value.Select(edit => (edit.Range, edit.NewText)).ToArray());
        CollectionAssert.AreEqual(new[] { (new Range(1, 0, 2, 0), string.Empty) }, intoTally["Globals.bas"]);
        CollectionAssert.AreEqual(new[] { (new Range(6, 0, 6, 0), "    Static gCount As Long\r\n"), (new Range(6, 4, 6, 12), string.Empty) },
            intoTally["Program.bas"], "declared before its use, which loses the name of its module");
        CollectionAssert.AreEqual(new[] { (new Range(2, 0, 3, 0), string.Empty), (new Range(4, 0, 4, 0), "    Static gTotal As Long\r\n") },
            moves[1].Edit!.Changes!.Single().Value.Select(edit => (edit.Range, edit.NewText)).ToArray());
    }

    // a variable of a class is a member of each of its objects: the refactoring does not move a Public one, and offers its move disabled, with why.
    [TestMethod]
    public async Task APublicVariableOfAProgramsClass_ThatTheClassUses_IsOfferedItsMoveDisabled_AtItsFinding()
    {
        (string, string) item = ("Item", ModuleWorkspace.ClassModule("Item", "Public Count As Long", "Public Sub Touch()", "    Count = Count + 1", "End Sub"));
        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "    Dim i As New Item", "    i.Touch", "End Sub");
        var (document, findings) = await CloserToUsageFindingsAsync("Item", program, [item]);

        var hidden = await ActionsAsync(document, findings.Single().Range, null, findings.Single());
        ClientShowsDisabledActions();
        var actions = await ActionsAsync(document, findings.Single().Range, null, findings.Single());

        Assert.IsFalse(
            hidden.Any(action => action.Kind == CodeActionHandler.RefactorMoveCloserToUsage), "a client that shows no disabled action is offered none");
        Assert.AreEqual(
            "'Count' is a member of each object of its class, which other modules can use: only a Private variable of a class module is moved into a "
            + "procedure.",
            actions.Single(action => action.Kind == CodeActionHandler.RefactorMoveCloserToUsage).Disabled?.Reason);
    }

    private const string BoardForm = "VERSION 5.00\r\nBegin VB.Form Board \r\n   Caption         =   \"Board\"\r\nEnd\r\nAttribute VB_Name = \"Board\"\r\n";

    private const string BoardUserForm
        = "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Board \r\n   Caption         =   \"Board\"\r\nEnd\r\nAttribute VB_Name = \"Board\"\r\n";

    private async Task<CodeAction?> PortFormActionAsync(string file, string text, CodeActionKind? only = null)
    {
        Hold(new WorkspaceDocument(file, Root, text, version: 1));
        CodeActionKind[]? kinds = only is { } kind ? [kind] : null;
        return (await ActionsAsync(DocumentUri.From(Path.Combine(Root, file)), new Range(0, 0, 0, 0), kinds))
            .SingleOrDefault(action => action.Kind == CodeActionHandler.SourcePortForm);
    }

    [TestMethod]
    [DataRow("Board.frm", BoardForm, true, DisplayName = "a VB6 form")]
    [DataRow("Board.frm", BoardUserForm, true, DisplayName = "a UserForm")]
    [DataRow("Board.frm", "Attribute VB_Name = \"Board\"\r\n", false, DisplayName = "a .frm with no form in it")]
    [DataRow("Board.cls", BoardForm, false, DisplayName = "a form's text in a class module")]
    [DataRow("Board.rdform", "Attribute VB_Name = \"Board\"\r\n", false, DisplayName = "a form that is ported")]
    public async Task AForm_IsOfferedItsPortToRDForms_AsACommandOfItsUri(string file, string text, bool offered)
    {
        _client = PortFormCommandTests.Client();

        var action = await PortFormActionAsync(file, text);

        Assert.AreEqual(offered, action is not null);
        if (action is not null)
        {
            Assert.AreEqual("Port to RDForms", action.Title);
            Assert.IsNull(action.Disabled);
            Assert.AreEqual(ServerCommands.PortForm, action.Command!.Name);
            Assert.AreEqual(DocumentUri.From(Path.Combine(Root, file)).ToString(), action.Command.Arguments!.Single().ToString());
        }
    }

    [TestMethod]
    public async Task ThePortOfAForm_IsASourceAction()
    {
        _client = PortFormCommandTests.Client();

        Assert.IsNotNull(await PortFormActionAsync("Board.frm", BoardForm, CodeActionKind.Source));
        Assert.IsNull(await PortFormActionAsync("Board.frm", BoardForm, CodeActionKind.QuickFix));
    }

    [TestMethod]
    public async Task ThePortOfAForm_IsDisabledWithWhy_ToAClientThatCannotMakeItsEdit()
    {
        _client = PortFormCommandTests.Client(tellsOfRenames: false);
        Assert.IsNull(await PortFormActionAsync("Board.frm", BoardForm), "a client that shows no disabled action is offered none");

        _client.TextDocument = new TextDocumentClientCapabilities { CodeAction = new CodeActionCapability { DisabledSupport = true } };
        var action = await PortFormActionAsync("Board.frm", BoardForm);

        StringAssert.StartsWith(action!.Disabled!.Reason, "This editor cannot make the changes of a port");
        Assert.IsNull(action.Command);
    }
}
