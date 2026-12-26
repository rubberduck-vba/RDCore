using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.External.Automation;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.DeclareAsClass;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Diagnostics;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Reflection;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// Declare As Class asked of a local declared <c>Object</c> or <c>Variant</c> (RD-VBAL §2.4.4): declared as the one class the code <c>Set</c>s it to, and, on a
/// <c>CreateObject</c> call of a class of a referenced library (<c>RDC00311</c>), the call written as <c>New</c>. Each declaration offered runs the same
/// program, compiles, and raises no new diagnostic; each refused one says why; and the code action offers it.
/// </summary>
[TestClass]
public sealed class DeclareAsClassServiceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-declareasclass-ws");

    // a library the project references, whose class is created by name or with New.
    private static readonly LibraryDescription Lab = new()
    {
        Name = "Lab",
        Classes =
        [
            new ClassDescription
            {
                Name = "Shelf",
                ProgId = "Lab.Shelf",
                IsCreatable = true,
                Members = [new MemberDescription { Name = "Label", Kind = RDCore.SDK.Runtime.Libraries.MemberKind.PropertyGet, Type = "String" }],
            },
        ],
    };

    private static readonly (string Name, string Source)[] Classes =
        [("Box", ModuleWorkspace.ClassModule("Box", "Option Explicit", "Public Label As String"))];

    private static readonly (string Name, string Source)[] GearAndCog =
    [
        ("Gear", ModuleWorkspace.ClassModule("Gear", "Option Explicit", "Public Property Get Cog() As Cog", "End Property")),
        ("Cog", ModuleWorkspace.ClassModule("Cog", "Option Explicit", "Public Sub Turn()", "End Sub")),
    ];

    private static ModuleWorkspace.WorkspaceLibraries Libraries() => new(["Lab"], new InMemoryLibrarySource(Lab), new ShelfServer());

    // the server of Lab.Shelf: a plain object, called by the name of the member.
    private sealed class Shelf
    {
        public string Label { get; set; } = "empty";
    }

    private sealed class ShelfServer : IAutomationServer
    {
        public bool IsAvailable => true;

        public object CreateObject(string progId) => string.Equals(progId, "Lab.Shelf", StringComparison.OrdinalIgnoreCase)
            ? new Shelf()
            : throw new AutomationException(unchecked((int)0x80040154), $"'{progId}' is not registered.");

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
            => typeof(Shelf).InvokeMember(member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase | BindingFlags.GetProperty,
                null, target, arguments, CultureInfo.InvariantCulture);

        public string? ClassNameOf(object target) => target is Shelf ? "Lab.Shelf" : null;

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Release(object handle)
        {
        }

        public void Advise(object source, IAutomationEventSink sink)
        {
        }

        public void Unadvise(object source)
        {
        }
    }

    private static Uri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName)).ToUri();

    private static (DeclareAsClassService Service, RenameService Rename, IWorkspaceDocumentService Documents, IParsingClientService Parsing) Workspace(
        string program, string file = "Program.bas", (string Name, string Source)[]? classes = null)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(Root);
        WorkspaceDocument[] modules =
        [
            new(file, Root, program, version: 3),
            .. Classes.Concat(classes ?? []).Select(each => new WorkspaceDocument(each.Name + ".cls", Root, each.Source, version: 1)),
        ];
        documents.GetAllDocuments().Returns(modules);
        // the client has them open, so their edits name the version it has.
        documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var module in modules)
        {
            var uri = module.Id.Uri.ToUri();
            var parse = new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(module));
            documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = module; return true; });
            parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
            parsing.TryGetCached(uri, module.Version, out Arg.Any<RDCore.SDK.Model.AST.ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        }

        parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));

        var source = new InMemoryLibrarySource(Lab);
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(
            call.Arg<Uri>(), ReferencedLibraries.Load(source, [new LibraryIdentity("Lab")], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var rename = new RenameService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options, NullLogger<RenameService>.Instance,
            OneProject.Registry(),
            librarySource: source);
        return (new DeclareAsClassService(rename, parsing), rename, documents, parsing);
    }

    private static string Program(params string[] body) => CodeActionFixture.Module(["Option Explicit", "Public Sub Main()", .. body, "End Sub"]);

    // where a word is, in the one line of the program that holds the text.
    private static SourceRange At(string program, string written, string word)
    {
        var lines = program.ReplaceLineEndings("\n").Split('\n');
        var line = Array.FindIndex(lines, text => text.Contains(written, StringComparison.Ordinal));
        Assert.AreEqual(line, Array.FindLastIndex(lines, text => text.Contains(written, StringComparison.Ordinal)), $"'{written}' is written once");
        var found = System.Text.RegularExpressions.Regex.Match(written, $@"\b{word}\b");
        Assert.IsTrue(found.Success, $"'{word}' is a word of '{written}'");
        var character = lines[line].IndexOf(written, StringComparison.Ordinal) + found.Index + 1;
        return new SourceRange(line, character, line, character);
    }

    // the declaration made: the program is what it says, compiles, raises nothing new, and prints what it printed.
    private static async Task AssertDeclaredAsync(string[] before, string[] after, string written, string word)
    {
        var program = Program(before);
        var answer = await Workspace(program).Service.DeclareAsync(Document("Program.bas"), At(program, written, word), CancellationToken.None);
        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(3, answer.Version);

        var declared = DeclarationEdits.ApplyTo(program, answer.Edits!);
        Assert.AreEqual(Program(after), declared);

        var said = (await CodeActionFixture.FindingsOfAsync(program, Classes, Libraries())).Select(Said).ToList();
        var appeared = (await CodeActionFixture.FindingsOfAsync(declared, Classes, Libraries())).Select(Said).Where(each => !said.Remove(each)).ToArray();
        Assert.IsEmpty(appeared, $"nothing new is found: {string.Join(" | ", appeared)}");

        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync(Classes, program, Libraries()), "the program compiles");
        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync(Classes, declared, Libraries()), "and compiles, declared");
        var ran = await ModuleWorkspace.RunAsync(Classes, program, Libraries());
        Assert.IsNotEmpty(ran, "the program prints");
        CollectionAssert.AreEqual(ran, await ModuleWorkspace.RunAsync(Classes, declared, Libraries()), "it does what it did");
    }

    private static string Said(AnalyzerFinding finding) => $"{finding.Code}: {finding.Message}";

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Object", DisplayName = "an Object")]
    [DataRow("Variant", DisplayName = "a Variant")]
    public async Task ALocalSetToObjectsOfOneClass_IsDeclaredAsTheClass(string type)
        => await AssertDeclaredAsync(
            [$"    Dim c As {type}", "    Set c = New Collection", "    c.Add 1", "    Debug.Print c.Count", "    Set c = Nothing",
                "    Debug.Print c Is Nothing"],
            ["    Dim c As VBA.Collection", "    Set c = New Collection", "    c.Add 1", "    Debug.Print c.Count", "    Set c = Nothing",
                "    Debug.Print c Is Nothing"],
            $"Dim c As {type}", "c");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ALocalSetToObjectsOfAClassOfTheProject_IsDeclaredAsItsName()
        => await AssertDeclaredAsync(
            ["    Dim b As Object", "    Set b = New Box", "    b.Label = \"x\"", "    Debug.Print b.Label"],
            ["    Dim b As Box", "    Set b = New Box", "    b.Label = \"x\"", "    Debug.Print b.Label"],
            "Dim b As Object", "Object");

    // a procedure that takes the local by value cannot Set it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ALocalPassedByValue_IsDeclaredAsTheClass()
        => await AssertDeclaredAsync(
            ["    Dim c As Object", "    Set c = New Collection", "    c.Add 1", "    Debug.Print Counted(c)", "End Sub",
                "Private Function Counted(ByVal o As Object) As Long", "    Counted = o.Count", "End Function", "Private Sub Other()"],
            ["    Dim c As VBA.Collection", "    Set c = New Collection", "    c.Add 1", "    Debug.Print Counted(c)", "End Sub",
                "Private Function Counted(ByVal o As Object) As Long", "    Counted = o.Count", "End Function", "Private Sub Other()"],
            "Dim c As Object", "c");

    // RDC00311: the call is written as New, and the local declared as its class.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACreateObjectCallOfAReferencedClass_IsWrittenAsNew_AndItsLocalDeclaredAsTheClass()
        => await AssertDeclaredAsync(
            ["    Dim s As Object", "    Set s = CreateObject(\"Lab.Shelf\")", "    Debug.Print s.Label"],
            ["    Dim s As Lab.Shelf", "    Set s = New Lab.Shelf", "    Debug.Print s.Label"],
            "CreateObject(\"Lab.Shelf\")", "CreateObject");

    [TestMethod]
    public async Task TheFindingOfRDC00311_CarriesTheRefactoring()
    {
        var found = await CodeActionFixture.FindingsOfAsync(
            Program("    Dim s As Object", "    Set s = CreateObject(\"Lab.Shelf\")", "    Debug.Print s.Label"), Classes, Libraries());

        Assert.AreEqual(RefactoringKinds.DeclareAsClass, found.Single(each => each.Id == RDCoreDiagnosticId.EarlyBindingOpportunity).Fixes?.Refactoring?.Kind);
    }

    // the value Set is itself a member of a declared class: the local is declared as the class that member is declared As.
    [TestMethod]
    public async Task ALocalSetToAMemberDeclaredAsAClass_IsDeclaredAsThatClass()
    {
        var program = Program("    Dim g As New Gear", "    Dim c As Object", "    Set c = g.Cog", "    c.Turn");

        var answer = await Workspace(program, classes: GearAndCog).Service
            .DeclareAsync(Document("Program.bas"), At(program, "Dim c As Object", "c"), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        StringAssert.Contains(DeclarationEdits.ApplyTo(program, answer.Edits!), "    Dim c As Cog");
    }

    // ---- refusals ----

    private static async Task AssertRefusedAsync(string[] body, string written, string word, DeclareAsClassPlan refused)
    {
        var program = Program(body);
        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync(Classes, program, Libraries()), "the premise: the program compiles");
        var (service, _, _, _) = Workspace(program);
        var offer = await service.OfferAsync(Document("Program.bas"), At(program, written, word), CancellationToken.None);
        var answer = await service.DeclareAsync(Document("Program.bas"), At(program, written, word), CancellationToken.None);

        Assert.AreEqual(DeclareAsClassService.RefusalOf(refused), offer?.Refusal);
        Assert.AreEqual(offer!.Refusal, answer.Refusal);
        Assert.IsNull(answer.Edits);
    }

    private static DeclareAsClassPlan Refused(string variable, DeclareAsClassRefusalKind kind, int? line = null, params string[] classes)
        => new(variable, null, [], new DeclareAsClassRefusal(kind, line, [.. classes]));

    [TestMethod]
    public async Task ALocalSetToObjectsOfTwoClasses_IsRefused_NamingThem()
        => await AssertRefusedAsync(
            ["    Dim c As Object", "    Set c = New Collection", "    Set c = New Box", "    Debug.Print TypeName(c)"], "Dim c As Object", "c",
            Refused("c", DeclareAsClassRefusalKind.SeveralClasses, null, "VBA.Collection", "Box"));

    // line 5 of the module: its name, Option Explicit, Main, the declaration. A kind is named, for a public test of an internal enum.
    [TestMethod]
    [DataRow("    Set c = Unknown()", "Private Function Unknown() As Object|End Function|Private Sub Other()", nameof(DeclareAsClassRefusalKind.UnknownClass),
        DisplayName = "a Set of no known class")]
    [DataRow("    Touch c", "Private Sub Touch(ByRef o As Object)", nameof(DeclareAsClassRefusalKind.PassedByReference), DisplayName = "a ByRef argument")]
    [DataRow("    For Each c In New Collection|    Next", "Private Sub Other()", nameof(DeclareAsClassRefusalKind.ForEachControl),
        DisplayName = "a For Each control variable")]
    public async Task AnObjectLocalThatMayBeSetToAnotherClass_IsRefused_SayingWhere(string written, string other, string kind)
        => await AssertRefusedAsync(
            ["    Dim c As Object", .. written.Split('|'), "    Set c = New Collection", "    Debug.Print c.Count", "End Sub", .. other.Split('|')],
            "Dim c As Object", "c", Refused("c", Enum.Parse<DeclareAsClassRefusalKind>(kind), 5));

    [TestMethod]
    [DataRow("    c = 1", nameof(DeclareAsClassRefusalKind.NotAnObjectWrite), DisplayName = "a Let")]
    [DataRow("    Debug.Print IsEmpty(c)", nameof(DeclareAsClassRefusalKind.ReadsEmpty), DisplayName = "a read before the first Set")]
    public async Task AVariantLocalThatMayHoldWhatIsNotAnObject_IsRefused_SayingWhere(string written, string kind)
        => await AssertRefusedAsync(
            ["    Dim c As Variant", written, "    Set c = New Collection", "    Debug.Print c.Count"], "Dim c As Variant", "c",
            Refused("c", Enum.Parse<DeclareAsClassRefusalKind>(kind), 5));

    [TestMethod]
    public async Task AStaticVariant_IsRefused()
        => await AssertRefusedAsync(
            ["    Static c As Variant", "    Set c = New Collection", "    Debug.Print c.Count"], "Static c As Variant", "c",
            Refused("c", DeclareAsClassRefusalKind.NotKnown));

    // what the class does not have is the compiler's to find, in the module the edit would leave: a class module of the project is a closed set of members.
    // An extensible class (a Collection, a library's) compiles a member it does not declare, and raises 438 when the line runs, as an Object does.
    [TestMethod]
    public async Task ALocalThatUsesAMemberTheClassDoesNotHave_IsRefused_ByTheCompileError()
    {
        const string declared = "Box";
        var program = Program("    Dim c As Object", "    Set c = New Box", "    c.Shuffle");
        var (service, _, _, _) = Workspace(program);
        var answer = await service.DeclareAsync(Document("Program.bas"), At(program, "Dim c As Object", "c"), CancellationToken.None);

        Assert.IsNotEmpty(
            await ModuleWorkspace.LoadErrorsAsync(Classes, program.Replace("As Object", $"As {declared}"), Libraries()),
            "the premise: declared, it does not compile");
        Assert.IsNull((await service.OfferAsync(Document("Program.bas"), At(program, "Dim c As Object", "c"), CancellationToken.None))?.Refusal);
        Assert.IsNull(answer.Edits);
        StringAssert.Contains(answer.Refusal, $"'{declared}'");
    }

    [TestMethod]
    [DataRow("    Dim c As Collection|    Set c = New Collection", "Dim c As Collection", DisplayName = "a local declared as a class")]
    [DataRow("    Dim c As Object|    Debug.Print c Is Nothing", "Dim c As Object", DisplayName = "a local Set to nothing")]
    [DataRow("    Dim c As Object|    Set c = New Collection|    Debug.Print c.Count", "Debug.Print c.Count", DisplayName = "a line that declares nothing")]
    public async Task NothingIsOffered_Where(string body, string written)
    {
        var program = Program(body.Split('|'));
        Assert.IsNull(await Workspace(program).Service.OfferAsync(Document("Program.bas"), At(program, written, "c"), CancellationToken.None));
    }

    // ---- the code action ----

    // a client asks for the fixes of a finding as quick fixes, and one that asks for the refactorings only is offered it as its own kind.
    [TestMethod]
    [DataRow("quickfix", "quickfix", false, DisplayName = "asked for the fixes")]
    [DataRow(null, "quickfix", false, DisplayName = "asked for everything")]
    [DataRow("refactor", RefactoringKinds.DeclareAsClass, false, DisplayName = "asked for the refactorings")]
    [DataRow("quickfix", "quickfix", true, DisplayName = "asked for the fixes, edit resolved")]
    public async Task TheDiagnosticOfRDC00311_IsFixedByThePreferredCodeAction(string? only, string kind, bool resolvesEdits)
    {
        var program = Program("    Dim s As Object", "    Set s = CreateObject(\"Lab.Shelf\")", "    Debug.Print s.Label");
        var at = At(program, "CreateObject(\"Lab.Shelf\")", "CreateObject");
        var diagnostic = new Diagnostic
        {
            Range = new Range(at.Start.Line, at.Start.Character - 1, at.Start.Line, at.Start.Character + 24),
            Code = RDCoreDiagnosticId.EarlyBindingOpportunity.ToCode().ToString(),
            Source = "RDCore",
            Message = "CreateObject",
            Data = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.DeclareAsClass } }.ToData(),
        };

        var handler = Handler(Workspace(program), resolvesEdits: resolvesEdits);
        var action = (await ActionsAsync(handler, only, new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character), diagnostic)).Single();
        if (resolvesEdits)
        {
            Assert.IsNull(action.Edit, "premise: the edit is made when the action is resolved");
            action = await handler.Handle(action, CancellationToken.None);
        }


        Assert.AreEqual(diagnostic, action.Diagnostics!.Single());
        Assert.AreEqual(kind, action.Kind.ToString());
        Assert.IsTrue(action.IsPreferred);
        Assert.AreEqual(3, action.Edit!.DocumentChanges!.Single().TextDocumentEdit!.TextDocument.Version);
    }


    // a program of the BASIC is read as a module with a header its document does not have, and the declaration is planned in the lines of that module (BasicProgramText.HeaderLines):
    // it is offered as it was, under its own kind, and not as the fix of the finding, until it is planned in the lines of the document.
    private const string Basic = "10 Dim s As Object\r\n20 Set s = CreateObject(\"Lab.Shelf\")\r\n30 Debug.Print s.Label\r\n";

    private static Diagnostic BasicFinding => new()
    {
        Range = new Range(1, 11, 1, 36),
        Code = RDCoreDiagnosticId.EarlyBindingOpportunity.ToCode().ToString(),
        Source = "RDCore",
        Message = "CreateObject",
        Data = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.DeclareAsClass } }.ToData(),
    };

    [TestMethod]
    [DataRow("quickfix", null, DisplayName = "asked for the fixes: none")]
    [DataRow("refactor", RefactoringKinds.DeclareAsClass, DisplayName = "asked for the refactorings: as it was")]
    public async Task TheDiagnosticOfRDC00311_IsNotAQuickFix_OnAProgramOfTheBasic(string only, string? kind)
    {
        var actions = await ActionsAsync(Handler(Workspace(Basic, "Main.rdc")), only, "Main.rdc", new Range(1, 0, 1, 0), BasicFinding);

        CollectionAssert.AreEqual(kind is null ? Array.Empty<string>() : [kind], actions.Select(action => action.Kind.ToString()).ToArray());
    }

    // the edit of a declaration is in the lines of the document, whatever kind it is offered under.
    [TestMethod]
    [Ignore("the declaration is planned in the lines of the module a program is read as, one line below those of its document (BasicProgramText.HeaderLines)")]
    public async Task TheDeclarationOfRDC00311_OnAProgramOfTheBasic_IsMadeInTheLinesOfTheDocument()
    {
        var action = (await ActionsAsync(Handler(Workspace(Basic, "Main.rdc")), "refactor", "Main.rdc", new Range(1, 0, 1, 0), BasicFinding)).Single();

        var edits = action.Edit!.DocumentChanges?.Single().TextDocumentEdit!.Edits ?? action.Edit.Changes!.Single().Value;
        var shown = string.Join("; ", edits.Select(each => $"{each.Range.Start.Line}:{each.Range.Start.Character}-{each.Range.End.Line}:{each.Range.End.Character}='{each.NewText}'"));
        Assert.AreEqual("0:9-0:18='As Lab.Shelf'; 1:11-1:36='New Lab.Shelf'", shown);
    }

    [TestMethod]
    public async Task TheCodeAction_IsResolvedToItsEdit_ForAClientThatResolvesIt()
    {
        var program = Program("    Dim c As Object", "    Set c = New Collection", "    Debug.Print c.Count");
        var handler = Handler(Workspace(program), resolvesEdits: true);
        var offered = (await ActionsAsync(handler, new Range(3, 9, 3, 9))).Single();

        var resolved = await handler.Handle(offered, CancellationToken.None);

        Assert.IsNull(offered.Edit);
        Assert.AreEqual("As VBA.Collection", resolved.Edit!.DocumentChanges!.Single().TextDocumentEdit!.Edits.Single().NewText);
    }

    [TestMethod]
    public async Task ARefusedDeclaration_IsOfferedDisabled_ToAClientThatShowsIt()
    {
        var program = Program("    Dim c As Object", "    Set c = New Collection", "    Set c = New Box");
        var shown = (await ActionsAsync(Handler(Workspace(program), showsDisabled: true), new Range(3, 9, 3, 9))).Single();
        var hidden = await ActionsAsync(Handler(Workspace(program)), new Range(3, 9, 3, 9));

        StringAssert.Contains(shown.Disabled?.Reason, "'Box'");
        Assert.IsEmpty(hidden);
    }

    private static CodeActionHandler Handler(
        (DeclareAsClassService Service, RenameService Rename, IWorkspaceDocumentService Documents, IParsingClientService Parsing) workspace,
        bool showsDisabled = false, bool resolvesEdits = false)
    {
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var handler = new CodeActionHandler(
            workspace.Rename, workspace.Documents, new System.IO.Abstractions.TestingHelpers.MockFileSystem(),
            new ExtractMethodService(workspace.Rename, workspace.Parsing, options, NoEditorDiagnostics.Service()),
            new MoveMemberService(workspace.Rename, workspace.Parsing),
            Substitute.For<IPlatformClientCapabilitiesService>(), new OmniSharp.Extensions.LanguageServer.Protocol.Serialization.LspSerializer(),
            declareAsClass: workspace.Service);
        ((OmniSharp.Extensions.LanguageServer.Protocol.IRegistration<CodeActionRegistrationOptions, CodeActionCapability>)handler).GetRegistrationOptions(
            new(), new ClientCapabilities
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

    // the declarations a client is offered for a range of the program, among its code actions.
    private static Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, Range range, params Diagnostic[] diagnostics)
        => ActionsAsync(handler, RefactoringKinds.DeclareAsClass, range, diagnostics);

    private static Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, string? only, Range range, params Diagnostic[] diagnostics)
        => ActionsAsync(handler, only, "Program.bas", range, diagnostics);

    // only: the kind the client asks for, none for every kind.
    private static async Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, string? only, string file, Range range, params Diagnostic[] diagnostics)
    {
        var actions = await handler.Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(DocumentUri.From(Document(file))),
            Range = range,
            Context = new CodeActionContext
            {
                Diagnostics = new Container<Diagnostic>(diagnostics),
                Only = only is null ? null : new Container<CodeActionKind>(new CodeActionKind(only)),
            },
        }, CancellationToken.None);
        return [.. actions!.Select(action => action.CodeAction!)];
    }
}
