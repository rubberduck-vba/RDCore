using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.GenerateFromUse;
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
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// Generate From Use asked at a compile error that says what the code uses is not defined (RD-VBAL §2.4.4): a variable declared, a procedure or a member of
/// a class written, each from the way the code uses it. Each one made leaves a project that compiles, and raises no new diagnostic but <c>RDC01023</c> on a
/// <c>ByRef</c> parameter of a stub; each refused one says why; and the code action offers it on the compile error.
/// </summary>
[TestClass]
public sealed class GenerateFromUseServiceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-generatefromuse-ws");

    private const string Todo = "TODO write the procedure";

    // what a stub's parameters raise until its body is written.
    private static readonly string[] StubCodes = ["RDC01013", "RDC01023"];

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Box", ModuleWorkspace.ClassModule("Box", "Option Explicit", "Public Label As String")),
        ("Crate", ModuleWorkspace.ClassModule("Crate", "Option Explicit", "Public Label As String")),
    ];

    private static Uri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName)).ToUri();

    private sealed record class Fixture(
        GenerateFromUseService Service, RenameService Rename, IWorkspaceDocumentService Documents, IParsingClientService Parsing);

    private static Fixture Workspace(string program, (string Name, string Source)[]? modules = null, bool integerReported = true)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(Root);
        WorkspaceDocument[] all =
        [
            new("Program.bas", Root, program, version: 3),
            .. Classes.Select(each => new WorkspaceDocument(each.Name + ".cls", Root, each.Source, version: 1)),
            .. (modules ?? []).Select(each => new WorkspaceDocument(each.Name + ".bas", Root, each.Source, version: 2)),
        ];
        documents.GetAllDocuments().Returns(all);
        // the client has them open, so their edits name the version it has.
        documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var module in all)
        {
            var uri = module.Id.Uri.ToUri();
            var parse = new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(module));
            documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = module; return true; });
            parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
            parsing.TryGetCached(uri, module.Version, out Arg.Any<RDCore.SDK.Model.AST.ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        }

        parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));

        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(
            call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var rename = new RenameService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options, NullLogger<RenameService>.Instance,
            OneProject.Registry());
        var disabled = Substitute.For<IDisabledDiagnostics>();
        disabled.Codes.Returns(integerReported
            ? new HashSet<RDCoreDiagnosticCode>()
            : new HashSet<RDCoreDiagnosticCode> { RDCoreDiagnosticId.IntegerDataTypeDeclaration.ToCode() });
        return new(new GenerateFromUseService(rename, parsing, disabled), rename, documents, parsing);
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
        var character = lines[line].IndexOf(written, StringComparison.Ordinal) + found.Index;
        return new SourceRange(line, character, line, character + word.Length);
    }

    // what the analyzers find in a module of the workspace, by its name.
    private static async Task<(string Text, SourceRange Range)[]> FindingsOfAsync(string program, (string Name, string Source)[] classes, string module)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(classes, program);
        var model = payload.Modules.Single(each => each.Module.Fragment.TrimStart('#') == module);
        var extension = module == "Program" ? ".bas" : ".cls";
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, module + extension));
        var source = module == "Program" ? program : classes.Single(each => each.Name == module).Source;
        return [.. CodeActionFixture.FindingsOf(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model))
            .Select(finding => ($"{finding.Code}: {finding.Message}", finding.Range))];
    }

    // whether a range is a parameter of a generated stub: on the line of a procedure's header, which the stub's body follows.
    private static bool IsStubParameter(string source, SourceRange range)
    {
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        var header = lines[range.Start.Line];
        var open = header.IndexOf('(');
        return range.Start.Line + 1 < lines.Length && lines[range.Start.Line + 1] == $"    Err.Raise 5 '{Todo}"
            && open >= 0 && open < range.Start.Character && range.End.Character <= header.LastIndexOf(')');
    }

    // what is made at a range: the edits of each document, applied to the program and the classes; the project then compiles, which it did not, and its
    // modules raise nothing new but RDC01013 and RDC01023, on the parameters of the stub.
    private static async Task<(string Program, (string Name, string Source)[] Classes)> AssertGeneratedAsync(
        string program, SourceRange at, (string Name, string Source)[]? modules = null, bool integerReported = true)
    {
        Assert.IsNotEmpty(await ModuleWorkspace.LoadErrorsAsync(Classes, modules ?? [], program), "the premise: the program does not compile");
        var answer = await Workspace(program, modules, integerReported).Service.GenerateAsync(Document("Program.bas"), at, CancellationToken.None);
        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(3, answer.Version);

        string Edited(string name, string source)
            => answer.Edit!.Documents.SingleOrDefault(document => Path.GetFileNameWithoutExtension(document.Uri!.LocalPath) == name) is { } edited
                ? DeclarationEdits.ApplyTo(source, edited.Edits)
                : source;
        var generated = Edited("Program", program);
        (string Name, string Source)[] classes = [.. Classes.Select(each => (each.Name, Edited(each.Name, each.Source)))];
        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync(classes, modules ?? [], generated), "the project compiles");

        foreach (var module in new[] { "Program" }.Concat(Classes.Select(each => each.Name)))
        {
            var source = module == "Program" ? generated : classes.Single(each => each.Name == module).Source;
            var said = (await FindingsOfAsync(program, Classes, module)).Select(each => each.Text).ToList();
            var appeared = (await FindingsOfAsync(generated, classes, module)).Where(each => !said.Remove(each.Text)).ToArray();
            bool Allowed((string Text, SourceRange Range) finding)
                => StubCodes.Any(code => finding.Text.StartsWith(code + ":", StringComparison.Ordinal)) && IsStubParameter(source, finding.Range)
                    // the user disabled RDC00201, which the fixture's analyzers report all the same.
                    || !integerReported && finding.Text.StartsWith("RDC00201:", StringComparison.Ordinal);
            Assert.IsTrue(appeared.All(Allowed),
                $"nothing new is found in {module} but {string.Join(", ", StubCodes)} on the stub's parameters: "
                + string.Join(" | ", appeared.Select(each => $"{each.Text} at {each.Range}")));
        }

        return (generated, classes);
    }

    // ---- variables ----

    [TestMethod]
    public async Task AVariableThatIsNotDefined_IsDeclaredBeforeTheFirstStatement_AsTheTypeItsUsesGiveIt()
    {
        var program = Program("    Dim count As Long", "    count = 3", "    total = count * 2", "    Debug.Print total");
        var (generated, classes) = await AssertGeneratedAsync(program, At(program, "total = count * 2", "total"));

        Assert.AreEqual(
            Program("    Dim total As Long", "    Dim count As Long", "    count = 3", "    total = count * 2", "    Debug.Print total"), generated);
        CollectionAssert.AreEqual(new[] { "6" }, await ModuleWorkspace.RunAsync(classes, generated));
    }

    [TestMethod]
    // a type character is written no more where the As clause says the type: RDC00307 reports it as obsolete.
    [DataRow("    title$ = \"done\"|    Debug.Print title$", "title$ = \"done\"", "title", "String", "    title = \"done\"|    Debug.Print title",
        DisplayName = "its type hint")]
    [DataRow("    items = Array(1, 2)|    Debug.Print UBound(items)", "items = Array(1, 2)", "items", "Variant", null, DisplayName = "no type its uses give")]
    [DataRow("    Dim small As Integer|    small = 2|    amount = small|    Debug.Print amount", "amount = small", "amount", "Long", null,
        DisplayName = "an Integer, which RDC00201 reports")]
    public async Task AVariableThatIsNotDefined_IsDeclaredAs(string body, string written, string name, string type, string? after)
    {
        var program = Program(body.Split('|'));
        var (generated, _) = await AssertGeneratedAsync(program, At(program, written, name));

        Assert.AreEqual(Program([$"    Dim {name} As {type}", .. (after ?? body).Split('|')]), generated);
    }

    [TestMethod]
    public async Task AnInteger_IsDeclaredAsItsType_WhenRDC00201IsDisabled()
    {
        var program = Program("    Dim small As Integer", "    small = 2", "    amount = small", "    Debug.Print amount");
        var (generated, _) = await AssertGeneratedAsync(program, At(program, "amount = small", "amount"), integerReported: false);

        StringAssert.Contains(generated, "    Dim amount As Integer");
    }

    // ---- procedures ----

    [TestMethod]
    public async Task ACallOfASubThatIsNotDefined_WritesAPrivateSubAfterTheCaller_WithAParameterOfEachArgument()
    {
        // no name of the program is a member's name: a procedure with a compile error counts no use of a name it has (Label), and the fix would count them.
        var program = Program("    Dim title As String", "    title = \"box\"", "    Dim count As Long", "    count = 2", "    Report title, count, 5",
            "    Debug.Print title");
        var (generated, _) = await AssertGeneratedAsync(program, At(program, "Report title, count, 5", "Report"));

        // title is read after the call, by reference; count is not; 5 is an Integer, which RDC00201 would report as a parameter.
        StringAssert.EndsWith(generated.ReplaceLineEndings("\n"), string.Join("\n", [
            "End Sub", "", "Private Sub Report(ByRef title As String, ByVal count As Long, ByVal thirdValue As Long)", $"    Err.Raise 5 '{Todo}",
            "End Sub", ""]));

        // what the stub raises until its body is written, on its parameters only: the check of AssertGeneratedAsync is not vacuous.
        var raised = (await FindingsOfAsync(generated, Classes, "Program")).Where(each => IsStubParameter(generated, each.Range))
            .Select(each => each.Text[..each.Text.IndexOf(':')]).ToArray();
        CollectionAssert.IsSubsetOf(StubCodes, raised, string.Join(", ", raised));
    }

    [TestMethod]
    [DataRow("    Dim mean As Double|    mean = Average(2.5)|    Debug.Print mean", "mean = Average(2.5)", "Average",
        "Private Function Average(ByVal firstValue As Double) As Double", DisplayName = "assigned: the type of its target")]
    [DataRow("    If IsReady() Then Debug.Print \"ready\"", "If IsReady() Then", "IsReady", "Private Function IsReady() As Boolean",
        DisplayName = "a condition: Boolean")]
    [DataRow("    Dim made As Object|    Set made = MakeOne()|    Debug.Print made Is Nothing", "Set made = MakeOne()", "MakeOne",
        "Private Function MakeOne() As Object", DisplayName = "Set: Object")]
    [DataRow("    Dim values(1 To 2) As Long|    values(1) = 4|    Fill values", "Fill values", "Fill", "Private Sub Fill(ByRef values() As Long)",
        DisplayName = "an array argument: by reference")]
    public async Task AProcedureThatIsNotDefined_IsWrittenFromItsUse(string body, string written, string name, string header)
    {
        var program = Program(body.Split('|'));
        var (generated, _) = await AssertGeneratedAsync(program, At(program, written, name));

        StringAssert.Contains(generated.ReplaceLineEndings("\n"), $"\n{header}\n    Err.Raise 5 '{Todo}\n");
    }

    [TestMethod]
    public async Task AProcedureAnotherModuleCallsToo_IsPublic()
    {
        (string Name, string Source)[] modules =
            [("Helper", ModuleWorkspace.StandardModule("Helper", "Option Explicit", "Public Sub Other()", "    Refresh", "End Sub"))];
        var program = Program("    Refresh");
        var (generated, _) = await AssertGeneratedAsync(program, At(program, "    Refresh", "Refresh"), modules);

        StringAssert.Contains(generated, "Public Sub Refresh()");
    }

    // ---- members ----

    [TestMethod]
    public async Task AMemberAClassOfTheProjectDoesNotHave_IsWrittenInItsModule()
    {
        var program = Program("    Dim box As Box", "    Set box = New Box", "    box.Pack 3");
        var (generated, classes) = await AssertGeneratedAsync(program, At(program, "box.Pack 3", "box"));

        Assert.AreEqual(program, generated, "the program is as it was");
        StringAssert.EndsWith(classes.Single(each => each.Name == "Box").Source.ReplaceLineEndings("\n"), string.Join("\n", [
            "Public Label As String", "", "Public Sub Pack(ByVal firstValue As Long)", $"    Err.Raise 5 '{Todo}", "End Sub", ""]));
    }

    [TestMethod]
    public async Task AMemberThatIsAssignedTo_IsAPairOfPropertyAccessors()
    {
        var program = Program("    Dim box As Box", "    Set box = New Box", "    box.Weight = 2.5", "    Debug.Print box.Weight");
        var (_, classes) = await AssertGeneratedAsync(program, At(program, "box.Weight = 2.5", "Weight"));

        var written = classes.Single(each => each.Name == "Box").Source.ReplaceLineEndings("\n");
        StringAssert.Contains(written, "Public Label As String\n\nPublic Property Get Weight()", "a blank line after the declarations");
        StringAssert.Contains(written, $"Public Property Get Weight() As Double\n    Err.Raise 5 '{Todo}\nEnd Property\n");
        StringAssert.Contains(written, $"Public Property Let Weight(ByVal value As Double)\n    Err.Raise 5 '{Todo}\nEnd Property\n");
    }

    // an Object is bound when the code runs: no compile error, but the class it is Set to is known.
    [TestMethod]
    public async Task AMemberOfAnObjectSetToOneClass_IsWrittenInThatClass()
    {
        var program = Program("    Dim thing As Object", "    Set thing = New Crate", "    thing.Unpack");
        var answer = await Workspace(program).Service.GenerateAsync(Document("Program.bas"), At(program, "thing.Unpack", "Unpack"), CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual("Crate", Path.GetFileNameWithoutExtension(answer.Edit!.Documents.Single().Uri!.LocalPath));
        StringAssert.Contains(answer.Edit.Documents.Single().Edits.Single().NewText, "Public Sub Unpack()");
    }

    // ---- refusals ----

    [TestMethod]
    public async Task AMemberOfAnObjectOfTwoClasses_IsRefused_NamingThem()
    {
        var program = Program("    Dim thing As Object", "    Set thing = New Box", "    Set thing = New Crate", "    thing.Unpack");
        var (service, _, _, _) = Workspace(program);
        var at = At(program, "thing.Unpack", "Unpack");

        var offer = await service.OfferAsync(Document("Program.bas"), at, CancellationToken.None);
        var answer = await service.GenerateAsync(Document("Program.bas"), at, CancellationToken.None);

        Assert.AreEqual(GenerateFromUseService.RefusalOf(new GenerateFromUsePlan(GenerateFromUseShape.Member, "Unpack", "Function", null, [],
            new GenerateFromUseRefusal(GenerateFromUseRefusalKind.SeveralClasses, ["Box", "Crate"]))), offer?.Refusal);
        Assert.AreEqual(offer!.Refusal, answer.Refusal);
        Assert.IsNull(answer.Edit);
    }

    // RDC00201 reports As Integer: a type hint or a ByRef argument says Integer, and Long would not compile.
    [TestMethod]
    [DataRow("    amount% = 2|    Debug.Print amount", "amount% = 2", "amount", "Variable", "Integer", DisplayName = "a type hint")]
    [DataRow("    Dim small As Integer|    small = 2|    Grow small|    Debug.Print small", "Grow small", "Grow", "Procedure", "Sub",
        DisplayName = "a ByRef argument")]
    public async Task AnIntegerThatRDC00201Reports_IsRefused(string body, string written, string name, string shape, string keyword)
    {
        var program = Program(body.Split('|'));
        var (service, _, _, _) = Workspace(program);

        var offer = await service.OfferAsync(Document("Program.bas"), At(program, written, name), CancellationToken.None);

        Assert.AreEqual(GenerateFromUseService.RefusalOf(new GenerateFromUsePlan(Enum.Parse<GenerateFromUseShape>(shape), name, keyword, null, [],
            new GenerateFromUseRefusal(GenerateFromUseRefusalKind.Integer))), offer?.Refusal);
    }

    [TestMethod]
    [DataRow("    Dim count As Long|    count = 1", "count = 1", "count", DisplayName = "a declared variable")]
    [DataRow("    Debug.Print Len(\"box\")", "Debug.Print Len", "Len", DisplayName = "a function of the standard library")]
    public async Task NothingIsOffered_Where(string body, string written, string word)
    {
        var program = Program(body.Split('|'));
        Assert.IsNull(await Workspace(program).Service.OfferAsync(Document("Program.bas"), At(program, written, word), CancellationToken.None));
    }

    // without Option Explicit, a name nothing declares is a local, which RDC00128 declares.
    [TestMethod]
    public async Task AnImplicitLocal_IsNotOffered()
    {
        var program = CodeActionFixture.Module(["Public Sub Main()", "    total = 2", "    Debug.Print total", "End Sub"]);
        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync(Classes, program), "the premise: the program compiles");

        Assert.IsNull(await Workspace(program).Service.OfferAsync(Document("Program.bas"), At(program, "total = 2", "total"), CancellationToken.None));
    }

    // ---- the code action ----

    private static Diagnostic CompileError(SourceRange at, int number) => new()
    {
        Range = new Range(at.Start.Line, at.Start.Character, at.End.Line, at.End.Character),
        Code = new RDCoreDiagnosticCode(RDCoreDiagnosticCode.CompilePrefix, number).ToString(),
        Source = "RDCore",
        Message = "not defined",
    };

    [TestMethod]
    [DataRow(9302, "total = 2", "total", "Declare 'total' As Long", DisplayName = "Variable not defined")]
    [DataRow(9331, "Report total", "Report", "Create Sub 'Report'", DisplayName = "Sub or Function not defined")]
    public async Task TheCompileError_IsFixedByTheCodeAction(int number, string written, string word, string title)
    {
        var program = Program(number == 9302 ? ["    total = 2", "    Debug.Print total"] : ["    Dim total As Long", "    Report total"]);
        var at = At(program, written, word);
        var diagnostic = CompileError(at, number);

        var action = (await ActionsAsync(Handler(Workspace(program)), new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character),
            diagnostic)).Single();

        Assert.AreEqual(title, action.Title);
        Assert.AreEqual(diagnostic, action.Diagnostics!.Single());
        Assert.AreEqual(3, action.Edit!.DocumentChanges!.Single().TextDocumentEdit!.TextDocument.Version);
    }

    [TestMethod]
    public async Task TheCodeAction_IsResolvedToItsEdit_ForAClientThatResolvesIt()
    {
        var program = Program("    total = 2", "    Debug.Print total");
        var at = At(program, "total = 2", "total");
        var handler = Handler(Workspace(program), resolvesEdits: true);
        var position = new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character);
        var offered = (await ActionsAsync(handler, position, CompileError(at, 9302))).Single();

        var resolved = await handler.Handle(offered, CancellationToken.None);

        Assert.IsNull(offered.Edit);
        StringAssert.Contains(resolved.Edit!.DocumentChanges!.Single().TextDocumentEdit!.Edits.Single().NewText, "Dim total As Long");
    }

    [TestMethod]
    public async Task ARefusedGeneration_IsOfferedDisabled_ToAClientThatShowsIt()
    {
        var program = Program("    amount% = 2", "    Debug.Print amount");
        var at = At(program, "amount% = 2", "amount");
        var range = new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character);

        var shown = (await ActionsAsync(Handler(Workspace(program), showsDisabled: true), range, CompileError(at, 9302))).Single();
        var hidden = await ActionsAsync(Handler(Workspace(program)), range, CompileError(at, 9302));

        StringAssert.Contains(shown.Disabled?.Reason, "RDC00201");
        Assert.IsEmpty(hidden);
    }

    private static CodeActionHandler Handler(Fixture workspace, bool showsDisabled = false, bool resolvesEdits = false)
    {
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var handler = new CodeActionHandler(
            workspace.Rename, workspace.Documents, new System.IO.Abstractions.TestingHelpers.MockFileSystem(),
            new ExtractMethodService(workspace.Rename, workspace.Parsing, options), new MoveMemberService(workspace.Rename, workspace.Parsing),
            Substitute.For<IPlatformClientCapabilitiesService>(), new OmniSharp.Extensions.LanguageServer.Protocol.Serialization.LspSerializer(),
            generateFromUse: workspace.Service);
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

    // the generations a client is offered for a range of the program, among its code actions.
    private static async Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, Range range, params Diagnostic[] diagnostics)
    {
        var actions = await handler.Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(DocumentUri.From(Document("Program.bas"))),
            Range = range,
            Context = new CodeActionContext
            {
                Diagnostics = new Container<Diagnostic>(diagnostics),
                Only = new Container<CodeActionKind>(CodeActionHandler.RefactorGenerateFromUse),
            },
        }, CancellationToken.None);
        return [.. actions!.Select(action => action.CodeAction!)];
    }
}
