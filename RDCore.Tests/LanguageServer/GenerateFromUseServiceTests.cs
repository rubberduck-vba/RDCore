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

    private static readonly (string Name, string Source)[] GearAndCog =
    [
        ("Gear", ModuleWorkspace.ClassModule("Gear", "Option Explicit", "Public Property Get Cog() As Cog", "End Property")),
        ("Cog", ModuleWorkspace.ClassModule("Cog", "Option Explicit", "Public Sub Turn()", "End Sub")),
    ];

    private static Uri Document(string fileName) => DocumentUri.From(Path.Combine(Root, fileName)).ToUri();

    private sealed record class Fixture(
        GenerateFromUseService Service, RenameService Rename, IWorkspaceDocumentService Documents, IParsingClientService Parsing);

    private static Fixture Workspace(
        string program, (string Name, string Source)[]? modules = null, bool integerReported = true, (string Name, string Source)[]? classes = null,
        System.IO.Abstractions.IFileSystem? fileSystem = null, (string Name, string Source)[]? sheets = null, bool excel = false,
        bool is64Bit = true)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(Root);
        WorkspaceDocument[] all =
        [
            new("Program.bas", Root, program, version: 3),
            .. Classes.Concat(classes ?? []).Select(each => new WorkspaceDocument(each.Name + ".cls", Root, each.Source, version: 1)),
            .. (modules ?? []).Select(each => new WorkspaceDocument(each.Name + ".bas", Root, each.Source, version: 2)),
            // the code of a worksheet, which the project says is a document module.
            .. (sheets ?? []).Select(each => new WorkspaceDocument(each.Name + ".doccls", Root, each.Source, version: 1)
            {
                Super = DocClassType.ExcelWorksheet,
            }),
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

        // the standard library, and Excel's for a project that references it: what a worksheet's code names of its worksheet.
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => [.. new LibrarySymbolProvider(call.Arg<Uri>(), excel
            ? LibrarySymbolProvider.Load(DocumentModuleTests.Excel.Source, [new RDCoreReference { Name = "Excel" }])
            : ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true).ProvideSymbols()]);
        var options = Options.Create(new SdkAppOptions
        {
            Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" },
            Environment = new SdkEnvironmentOptions { Is64Bit = is64Bit },
        });
        var rename = new RenameService(
            documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options, NullLogger<RenameService>.Instance,
            OneProject.Registry());
        var disabled = Substitute.For<IDisabledDiagnostics>();
        disabled.Codes.Returns(integerReported
            ? new HashSet<RDCoreDiagnosticCode>()
            : new HashSet<RDCoreDiagnosticCode> { RDCoreDiagnosticId.IntegerDataTypeDeclaration.ToCode() });
        return new(new GenerateFromUseService(rename, parsing, fileSystem ?? new System.IO.Abstractions.TestingHelpers.MockFileSystem(), disabled),
            rename, documents, parsing);
    }

    // what is offered at a range in a module the code has: one offer, or none.
    private static async Task<GenerateFromUseOffer?> OfferAsync(GenerateFromUseService service, SourceRange at)
        => (await service.OfferAsync(Document("Program.bas"), at, createsFiles: true, CancellationToken.None)).SingleOrDefault(offer => offer.Module is null);

    // what is written at a range in a module the code has.
    private static Task<GenerateFromUseAnswer> GenerateAsync(GenerateFromUseService service, SourceRange at)
        => service.GenerateAsync(Document("Program.bas"), at, module: null, createsFiles: true, CancellationToken.None);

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
    private static async Task<(string Text, SourceRange Range)[]> FindingsOfAsync(
        string program, (string Name, string Source)[] classes, string module, (string Name, string Source)[]? modules = null)
    {
        var payload = await ModuleWorkspace.SemanticsAsync(classes, program, modules: modules);
        var model = payload.Modules.Single(each => each.Module.Fragment.TrimStart('#') == module);
        var standard = (modules ?? []).Where(each => each.Name == module).ToArray();
        var extension = module == "Program" || standard.Length > 0 ? ".bas" : ".cls";
        var uri = new Uri(Path.Combine(ModuleWorkspace.Root, module + extension));
        var source = module == "Program" ? program : standard.Concat(classes).First(each => each.Name == module).Source;
        return [.. CodeActionFixture.FindingsOf(new ModuleAnalysisContext(uri, new ModuleParser().Parse(uri, source), model))
            .Select(finding => ($"{finding.Code}: {finding.Message}", finding.Range))];
    }

    // whether a range is a parameter of a generated stub: on the line of a procedure's header, which the stub's body follows, after the procedure's attributes.
    private static bool IsStubParameter(string source, SourceRange range)
    {
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        var header = lines[range.Start.Line];
        var open = header.IndexOf('(');
        var body = lines.Skip(range.Start.Line + 1).SkipWhile(line => line.StartsWith("Attribute ", StringComparison.Ordinal)).FirstOrDefault();
        return body == $"    Err.Raise 5 '{Todo}" && open >= 0 && open < range.Start.Character && range.End.Character <= header.LastIndexOf(')');
    }

    // what is made at a range: the edits of each document, applied to the program and the classes; the project then compiles, which it did not, and its
    // modules raise nothing new but RDC01013 and RDC01023, on the parameters of the stub.
    private static async Task<(string Program, (string Name, string Source)[] Classes)> AssertGeneratedAsync(
        string program, SourceRange at, (string Name, string Source)[]? modules = null, bool integerReported = true)
        => await AssertGeneratedAsync(program, at, modules, integerReported, classes: null) is var (generated, classes, _) ? (generated, classes) : default;

    // the same, with the workspace's own classes and more, and the standard modules as they are made too.
    private static async Task<(string Program, (string Name, string Source)[] Classes, (string Name, string Source)[] Modules)> AssertGeneratedAsync(
        string program, SourceRange at, (string Name, string Source)[]? modules, bool integerReported, (string Name, string Source)[]? classes)
    {
        (string Name, string Source)[] before = [.. Classes.Concat(classes ?? [])];
        Assert.IsNotEmpty(await ModuleWorkspace.LoadErrorsAsync(before, modules ?? [], program), "the premise: the program does not compile");
        var answer = await GenerateAsync(Workspace(program, modules, integerReported, classes).Service, at);
        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(3, answer.Version);

        string Edited(string name, string source)
            => answer.Edit!.Documents.SingleOrDefault(document => Path.GetFileNameWithoutExtension(document.Uri!.LocalPath) == name) is { } edited
                ? DeclarationEdits.ApplyTo(source, edited.Edits)
                : source;
        var generated = Edited("Program", program);
        (string Name, string Source)[] after = [.. before.Select(each => (each.Name, Edited(each.Name, each.Source)))];
        (string Name, string Source)[] made = [.. (modules ?? []).Select(each => (each.Name, Edited(each.Name, each.Source)))];
        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync(after, made, generated), "the project compiles");

        foreach (var module in new[] { "Program" }.Concat(before.Select(each => each.Name)).Concat(made.Select(each => each.Name)))
        {
            var source = module == "Program" ? generated : after.Concat(made).Single(each => each.Name == module).Source;
            var said = (await FindingsOfAsync(program, before, module, modules)).Select(each => each.Text).ToList();
            var appeared = (await FindingsOfAsync(generated, after, module, made)).Where(each => !said.Remove(each.Text)).ToArray();
            bool Allowed((string Text, SourceRange Range) finding)
                => StubCodes.Any(code => finding.Text.StartsWith(code + ":", StringComparison.Ordinal)) && IsStubParameter(source, finding.Range)
                    // the user disabled RDC00201, which the fixture's analyzers report all the same.
                    || !integerReported && finding.Text.StartsWith("RDC00201:", StringComparison.Ordinal);
            Assert.IsTrue(appeared.All(Allowed),
                $"nothing new is found in {module} but {string.Join(", ", StubCodes)} on the stub's parameters: "
                + string.Join(" | ", appeared.Select(each => $"{each.Text} at {each.Range}")));
        }

        return (generated, after, made);
    }

    // ---- variables ----

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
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
    [TestCategory(TestCategories.Slow)]
    public async Task AVariableThatIsNotDefined_IsDeclaredAs(string body, string written, string name, string type, string? after)
    {
        var program = Program(body.Split('|'));
        var (generated, _) = await AssertGeneratedAsync(program, At(program, written, name));

        Assert.AreEqual(Program([$"    Dim {name} As {type}", .. (after ?? body).Split('|')]), generated);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnInteger_IsDeclaredAsItsType_WhenRDC00201IsDisabled()
    {
        var program = Program("    Dim small As Integer", "    small = 2", "    amount = small", "    Debug.Print amount");
        var (generated, _) = await AssertGeneratedAsync(program, At(program, "amount = small", "amount"), integerReported: false);

        StringAssert.Contains(generated, "    Dim amount As Integer");
    }

    // ---- procedures ----

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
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
    [TestCategory(TestCategories.Slow)]
    public async Task AProcedureThatIsNotDefined_IsWrittenFromItsUse(string body, string written, string name, string header)
    {
        var program = Program(body.Split('|'));
        var (generated, _) = await AssertGeneratedAsync(program, At(program, written, name));

        StringAssert.Contains(generated.ReplaceLineEndings("\n"), $"\n{header}\n    Err.Raise 5 '{Todo}\n");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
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
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberAClassOfTheProjectDoesNotHave_IsWrittenInItsModule()
    {
        var program = Program("    Dim box As Box", "    Set box = New Box", "    box.Pack 3");
        var (generated, classes) = await AssertGeneratedAsync(program, At(program, "box.Pack 3", "box"));

        Assert.AreEqual(program, generated, "the program is as it was");
        StringAssert.EndsWith(classes.Single(each => each.Name == "Box").Source.ReplaceLineEndings("\n"), string.Join("\n", [
            "Public Label As String", "", "Public Sub Pack(ByVal firstValue As Long)", $"    Err.Raise 5 '{Todo}", "End Sub", ""]));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberThatIsAssignedTo_IsAPairOfPropertyAccessors()
    {
        var program = Program("    Dim box As Box", "    Set box = New Box", "    box.Weight = 2.5", "    Debug.Print box.Weight");
        var (_, classes) = await AssertGeneratedAsync(program, At(program, "box.Weight = 2.5", "Weight"));

        var written = classes.Single(each => each.Name == "Box").Source.ReplaceLineEndings("\n");
        StringAssert.Contains(written, "Public Label As String\n\nPublic Property Get Weight()", "a blank line after the declarations");
        StringAssert.Contains(written, $"Public Property Get Weight() As Double\n    Err.Raise 5 '{Todo}\nEnd Property\n");
        StringAssert.Contains(written, $"Public Property Let Weight(ByVal value As Double)\n    Err.Raise 5 '{Todo}\nEnd Property\n");
    }

    // the type a member's uses give is resolved where they are written: an Enum is a Long, assigned with Let; a Type is not a property's.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberAssignedAnEnum_IsAPairOfPropertyAccessors_WithLet()
    {
        var program = Program("    Dim box As Box", "    Set box = New Box", "    Dim c As Colors", "    c = Green", "    box.Shade = c");
        var (_, classes) = await AssertGeneratedAsync(program, At(program, "box.Shade = c", "Shade"), Helper("Public Enum Colors|    Red|    Green|End Enum"));

        var written = classes.Single(each => each.Name == "Box").Source.ReplaceLineEndings("\n");
        StringAssert.Contains(written, $"Public Property Let Shade(ByVal value As Colors)\n    Err.Raise 5 '{Todo}\nEnd Property\n");
        Assert.IsFalse(written.Contains("Property Set Shade", StringComparison.Ordinal), written);
    }

    // MS-VBAL §2.2: a LongPtr is a number, whatever the bitness of the environment.
    [TestMethod]
    [DataRow(true, DisplayName = "64-bit")]
    [DataRow(false, DisplayName = "32-bit")]
    public async Task AMemberAssignedALongPtr_IsAPairOfPropertyAccessors_WithLet(bool is64Bit)
    {
        var program = Program("    Dim box As Box", "    Set box = New Box", "    Dim p As LongPtr", "    box.Handle = p");
        var answer = await GenerateAsync(Workspace(program, is64Bit: is64Bit).Service, At(program, "box.Handle = p", "Handle"));

        Assert.IsNull(answer.Refusal, answer.Refusal);
        var written = DeclarationEdits.ApplyTo(Classes.Single(each => each.Name == "Box").Source, answer.Edit!.Documents.Single().Edits);
        StringAssert.Contains(written, "Public Property Let Handle(ByVal value As LongPtr)");
        Assert.IsFalse(written.Contains("Property Set Handle", StringComparison.Ordinal), written);
    }

    [TestMethod]
    public async Task AMemberAssignedAType_IsNotOffered()
    {
        var program = Program("    Dim box As Box", "    Set box = New Box", "    Dim r As Record", "    box.Data = r");
        var (service, _, _, _) = Workspace(program, Helper("Public Type Record|    Value As Long|End Type"));

        Assert.IsNull(await OfferAsync(service, At(program, "box.Data = r", "Data")));
    }

    // an Object is bound when the code runs: no compile error, but the class it is Set to is known.
    [TestMethod]
    public async Task AMemberOfAnObjectSetToOneClass_IsWrittenInThatClass()
    {
        var program = Program("    Dim thing As Object", "    Set thing = New Crate", "    thing.Unpack");
        var answer = await GenerateAsync(Workspace(program).Service, At(program, "thing.Unpack", "Unpack"));

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual("Crate", Path.GetFileNameWithoutExtension(answer.Edit!.Documents.Single().Uri!.LocalPath));
        StringAssert.Contains(answer.Edit.Documents.Single().Edits.Single().NewText, "Public Sub Unpack()");
    }

    // the value Set is itself a member of a declared class: the member is written in the class that member is declared As.
    [TestMethod]
    public async Task AMemberOfAnObjectSetToAMemberDeclaredAsAClass_IsWrittenInThatClass()
    {
        var program = Program("    Dim g As New Gear", "    Dim thing As Object", "    Set thing = g.Cog", "    thing.Unpack 3");
        var answer = await GenerateAsync(Workspace(program, classes: GearAndCog).Service, At(program, "thing.Unpack 3", "Unpack"));

        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual("Cog", Path.GetFileNameWithoutExtension(answer.Edit!.Documents.Single().Uri!.LocalPath));
        StringAssert.Contains(answer.Edit.Documents.Single().Edits.Single().NewText, "Public Sub Unpack(ByVal firstValue As Long)");
    }

    // a standard module of the project that the code names: the member is Public there, after the module's last procedure, or else its declarations.
    [TestMethod]
    [DataRow("Option Explicit", "    Helper.Pack 3", "Helper.Pack 3", "Pack", "Option Explicit", "Public Sub Pack(ByVal firstValue As Long)", "End Sub",
        DisplayName = "a Sub, in a module with no procedure")]
    [DataRow("Option Explicit|Public Sub Other()|End Sub", "    Dim total As Long|    total = Helper.Weight(2)|    Debug.Print total", "Helper.Weight(2)",
        "Weight", "End Sub", "Public Function Weight(ByVal firstValue As Long) As Long", "End Function",
        DisplayName = "a Function, after the module's last procedure")]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberAStandardModuleOfTheProjectDoesNotHave_IsWrittenPublicInIt(
        string module, string body, string written, string word, string before, string header, string end)
    {
        var program = Program(body.Split('|'));
        (string Name, string Source)[] modules = [("Helper", ModuleWorkspace.StandardModule("Helper", module.Split('|')))];
        var (generated, _, made) = await AssertGeneratedAsync(program, At(program, written, word), modules, integerReported: true, classes: null);

        Assert.AreEqual(program, generated, "the program is as it was");
        StringAssert.EndsWith(made.Single().Source.ReplaceLineEndings("\n"), string.Join("\n", [before, "", header, $"    Err.Raise 5 '{Todo}", end, ""]));
    }

    // a class reached through its default instance: the object the code names is of that class.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberOfAClassReachedThroughItsDefaultInstance_IsWrittenInTheClass()
    {
        (string Name, string Source)[] shelf =
            [("Shelf", ModuleWorkspace.ClassModule("Shelf", "Attribute VB_PredeclaredId = True", "Option Explicit", "Public Label As String"))];
        var program = Program("    Shelf.Stack 3");
        var (generated, classes, _) = await AssertGeneratedAsync(program, At(program, "Shelf.Stack 3", "Stack"), modules: null, integerReported: true, shelf);

        Assert.AreEqual(program, generated, "the program is as it was");
        StringAssert.EndsWith(classes.Single(each => each.Name == "Shelf").Source.ReplaceLineEndings("\n"), string.Join("\n", [
            "Public Label As String", "", "Public Sub Stack(ByVal firstValue As Long)", $"    Err.Raise 5 '{Todo}", "End Sub", ""]));
    }

    // a member of a module of a referenced library: the code of the library is not the workspace's to write.
    [TestMethod]
    [DataRow("    Strings.TryStuff 1", "Strings.TryStuff 1", "Strings", DisplayName = "a standard module of the standard library")]
    [DataRow("    Dim c As Object|    Set c = New Collection|    c.TryStuff 1", "c.TryStuff 1", "Collection",
        DisplayName = "a class of the standard library that an Object is Set to")]
    public async Task AMemberOfAModuleOfAReferencedLibrary_IsRefused_NamingTheModule(string body, string written, string module)
    {
        var program = Program(body.Split('|'));
        var (service, _, _, _) = Workspace(program);
        var at = At(program, written, "TryStuff");

        var offer = await OfferAsync(service, at);
        var answer = await GenerateAsync(service, at);

        Assert.AreEqual(GenerateFromUseService.RefusalOf(new GenerateFromUsePlan(GenerateFromUseShape.Member, "TryStuff", "Sub", null, [],
            new GenerateFromUseRefusal(GenerateFromUseRefusalKind.ReferencedModule, [module]))), offer?.Refusal);
        Assert.AreEqual(offer!.Refusal, answer.Refusal);
        Assert.IsNull(answer.Edit);
    }

    // a member accessed on a variable of a type nothing declares: the class is offered there too, as it is at the As clause, with the member.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberOfAVariableOfATypeNothingDeclares_OffersItsClass()
    {
        var program = Program("    Dim c As Foo", "    Set c = New Foo", "    c.TrySomething 1");
        var at = At(program, "c.TrySomething 1", "TrySomething");

        var offers = await Workspace(program).Service.OfferAsync(Document("Program.bas"), at, createsFiles: true, CancellationToken.None);
        var (text, _, _) = await AssertCreatedAsync(program, at, GeneratedModuleKind.ClassModule);

        var offer = offers.SingleOrDefault(each => each.Module is GeneratedModuleKind.ClassModule);
        Assert.IsNotNull(offer, string.Join(" | ", offers.Select(each => $"{each.Module}: {each.Title}")));
        Assert.IsNull(offer.Refusal, offer.Refusal);
        StringAssert.Contains(text, "Public Sub TrySomething(ByVal firstValue As Long)");
    }

    // a document module is a module of the project like any other: what its own code calls is written in it. In another module its name stands for no
    // document, since RD-VBA hosts none: there `Sheet1.Run` is a name not defined, which no member written in the sheet would define.
    [TestMethod]
    public async Task AProcedureTheCodeOfADocumentModuleCalls_IsWrittenInIt()
    {
        var sheet = ModuleWorkspace.StandardModule("Sheet1", "Option Explicit", "Public Sub Reset()", "    TryStuff 42", "End Sub");
        var (service, _, _, _) = Workspace(Program("    Debug.Print 1"), sheets: [("Sheet1", sheet)]);

        var answer = await service.GenerateAsync(
            Document("Sheet1.doccls"), At(sheet, "TryStuff 42", "TryStuff"), module: null, createsFiles: true, CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        var written = answer.Edit!.Documents.Single();
        Assert.AreEqual("Sheet1.doccls", Path.GetFileName(written.Uri!.LocalPath));
        StringAssert.Contains(written.Edits.Single().NewText, "Private Sub TryStuff(ByVal firstValue As Long)");
    }

    // Me is early-bound in a worksheet's module as in a class (MS-VBAL §5.6.11): with Excel referenced, a member neither the module nor its worksheet
    // declares is "Method or data member not found" (Excel-verified), and it is written in the module, Public, as Me reaches its Public members only.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberTheCodeOfAWorksheetUsesOnMe_IsWrittenInItsModule()
    {
        var sheet = string.Join("\r\n", "Option Explicit", "Public Sub Fill()", "    Me.Stack 3", "    Debug.Print Me.Name", "End Sub", "");
        Assert.IsNotEmpty(await ModuleWorkspace.LoadDocumentsAsync([("Sheet1", sheet, DocClassType.ExcelWorksheet)], Program("    Debug.Print 1"),
            DocumentModuleTests.Excel), "the premise: the worksheet's module does not compile");
        var (service, _, _, _) = Workspace(Program("    Debug.Print 1"), sheets: [("Sheet1", sheet)], excel: true);

        var answer = await service.GenerateAsync(
            Document("Sheet1.doccls"), At(sheet, "Me.Stack 3", "Stack"), module: null, createsFiles: true, CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        var written = answer.Edit!.Documents.Single();
        Assert.AreEqual("Sheet1.doccls", Path.GetFileName(written.Uri!.LocalPath));
        var after = DeclarationEdits.ApplyTo(sheet, written.Edits);
        StringAssert.Contains(after.ReplaceLineEndings("\n"), $"Public Sub Stack(ByVal firstValue As Long)\n    Err.Raise 5 '{Todo}\nEnd Sub\n");
        var errors = await ModuleWorkspace.LoadDocumentsAsync([("Sheet1", after, DocClassType.ExcelWorksheet)], Program("    Debug.Print 1"),
            DocumentModuleTests.Excel);
        Assert.IsEmpty(errors, "the worksheet's module compiles: " + string.Join("\n", errors));
    }

    // ---- refusals ----

    [TestMethod]
    public async Task AMemberOfAnObjectOfTwoClasses_IsRefused_NamingThem()
    {
        var program = Program("    Dim thing As Object", "    Set thing = New Box", "    Set thing = New Crate", "    thing.Unpack");
        var (service, _, _, _) = Workspace(program);
        var at = At(program, "thing.Unpack", "Unpack");

        var offer = await OfferAsync(service, at);
        var answer = await GenerateAsync(service, at);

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

        var offer = await OfferAsync(service, At(program, written, name));

        Assert.AreEqual(GenerateFromUseService.RefusalOf(new GenerateFromUsePlan(Enum.Parse<GenerateFromUseShape>(shape), name, keyword, null, [],
            new GenerateFromUseRefusal(GenerateFromUseRefusalKind.Integer))), offer?.Refusal);
    }

    [TestMethod]
    [DataRow("    Dim count As Long|    count = 1", "count = 1", "count", DisplayName = "a declared variable")]
    [DataRow("    Debug.Print Len(\"box\")", "Debug.Print Len", "Len", DisplayName = "a function of the standard library")]
    [DataRow("    Me.Stack 3", "Me.Stack 3", "Stack", DisplayName = "Me, in a standard module")]
    public async Task NothingIsOffered_Where(string body, string written, string word)
    {
        var program = Program(body.Split('|'));
        Assert.IsEmpty(
            await Workspace(program).Service.OfferAsync(Document("Program.bas"), At(program, written, word), createsFiles: true, CancellationToken.None));
    }

    // without Option Explicit, a name nothing declares is a local, which RDC00128 declares.
    [TestMethod]
    public async Task AnImplicitLocal_IsNotOffered()
    {
        var program = CodeActionFixture.Module(["Public Sub Main()", "    total = 2", "    Debug.Print total", "End Sub"]);
        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync(Classes, program), "the premise: the program compiles");

        Assert.IsEmpty(await Workspace(program).Service.OfferAsync(Document("Program.bas"), At(program, "total = 2", "total"), createsFiles: true,
            CancellationToken.None));
    }

    // ---- Me ----

    // the object the code of a class names with Me is of that class (MS-VBAL §5.6.11): a member it does not have is written in it, Public, as Me reaches a
    // class's Public members only.
    [TestMethod]
    [DataRow("    Me.Stack 3", "Me.Stack 3", "Stack", "Public Sub Stack(ByVal firstValue As Long)|    Err.Raise 5 '{0}|End Sub", DisplayName = "a Sub called")]
    [DataRow("    Me.Weight = 2.5|    Debug.Print Me.Weight", "Me.Weight = 2.5", "Weight",
        "Public Property Get Weight() As Double|    Err.Raise 5 '{0}|End Property|"
            + "|Public Property Let Weight(ByVal value As Double)|    Err.Raise 5 '{0}|End Property",
        DisplayName = "a property assigned and read")]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberTheCodeOfAClassUsesOnMe_IsWrittenInTheClass(string body, string written, string word, string member)
    {
        var shelf = ModuleWorkspace.ClassModule("Shelf", ["Option Explicit", "Public Label As String", "", "Public Sub Fill()", .. body.Split('|'), "End Sub"]);
        var program = Program("    Dim s As Shelf", "    Set s = New Shelf", "    s.Fill");
        Assert.IsNotEmpty(await ModuleWorkspace.LoadErrorsAsync([.. Classes, ("Shelf", shelf)], program), "the premise: the class does not compile");

        var answer = await Workspace(program, classes: [("Shelf", shelf)]).Service.GenerateAsync(
            Document("Shelf.cls"), At(shelf, written, word), module: null, createsFiles: true, CancellationToken.None);

        Assert.IsNull(answer.Refusal, answer.Refusal);
        var edited = answer.Edit!.Documents.Single();
        Assert.AreEqual("Shelf", Path.GetFileNameWithoutExtension(edited.Uri!.LocalPath));
        var after = DeclarationEdits.ApplyTo(shelf, edited.Edits);
        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync([.. Classes, ("Shelf", after)], program), "the project compiles");
        StringAssert.EndsWith(after.ReplaceLineEndings("\n"), string.Join("\n", ["End Sub", "", .. string.Format(member, Todo).Split('|'), ""]));
    }

    // what the class declares Private, Me does not reach: a member of the name is not written again.
    [TestMethod]
    public async Task AMemberOfMeThatTheClassDeclaresPrivate_IsNotWrittenAgain()
    {
        var shelf = ModuleWorkspace.ClassModule("Shelf",
            ["Option Explicit", "Public Sub Fill()", "    Me.Stack 3", "End Sub", "", "Private Sub Stack(ByVal count As Long)", "End Sub"]);

        var answer = await Workspace(Program(), classes: [("Shelf", shelf)]).Service.GenerateAsync(
            Document("Shelf.cls"), At(shelf, "Me.Stack 3", "Stack"), module: null, createsFiles: true, CancellationToken.None);

        Assert.IsNull(answer.Edit, string.Join(" | ", answer.Edit?.Documents.SelectMany(each => each.Edits).Select(each => each.NewText) ?? []));
    }

    // a Private Property Let beside a public Property Get: the compile error is "Method or data member not found", and the member is one the class declares,
    // so none of the name is written again.
    [TestMethod]
    public async Task AMemberWhosePropertyLetIsPrivate_IsNotWrittenAgain()
    {
        (string Name, string Source)[] classes = [("Vault", ModuleWorkspace.ClassModule("Vault", "Option Explicit",
            "Public Property Get Weight() As Long", "End Property", "Private Property Let Weight(ByVal v As Long)", "End Property"))];
        var program = Program("    Dim v As New Vault", "    v.Weight = 5");
        Assert.IsNotEmpty(await ModuleWorkspace.LoadErrorsAsync([.. Classes, .. classes], program), "the premise: the program does not compile");

        Assert.IsEmpty(await Workspace(program, classes: classes).Service.OfferAsync(
            Document("Program.bas"), At(program, "v.Weight = 5", "Weight"), createsFiles: true, CancellationToken.None));
    }

    // ---- modules (RD-VBAL §2.4.4.6) ----

    // a standard module of the workspace beside Program, which uses or declares what a test needs there.
    private static (string Name, string Source)[] Helper(string? body)
        => body is null ? [] : [("Helper", ModuleWorkspace.StandardModule("Helper", ["Option Explicit", .. body.Split('|')]))];

    // the modules offered at a range: each kind, with its title and why it is refused.
    private static async Task<GenerateFromUseOffer[]> ModuleOffersAsync(Fixture workspace, SourceRange at, bool createsFiles = true)
        => [.. (await workspace.Service.OfferAsync(Document("Program.bas"), at, createsFiles, CancellationToken.None))
            .Where(offer => offer.Module is not null)];

    // RDC00123 on a bang access of the program: it says what the access calls, which is the default member the module gives it, and is no finding of it.
    private static bool IsBangHint(string source, (string Text, SourceRange Range) finding)
        => finding.Text.StartsWith("RDC00123:", StringComparison.Ordinal) && finding.Range.Start.Line == finding.Range.End.Line
            && source.ReplaceLineEndings("\n").Split('\n')[finding.Range.Start.Line][finding.Range.Start.Character..finding.Range.End.Character].Contains('!');

    // the module created at a range: the edit creates its file beside the program and writes the module's whole text in it, and edits nothing else. The project
    // then compiles, and the program and the module raise nothing new but RDC01013 and RDC01023 on the parameters of a stub, and RDC00123 on a bang access.
    private static async Task<(string Text, (string Name, string Source)[] Classes, (string Name, string Source)[] Modules)> AssertCreatedAsync(
        string program, SourceRange at, GeneratedModuleKind kind, (string Name, string Source)[]? modules = null,
        (string Name, string Source)[]? classes = null)
    {
        var answer = await Workspace(program, modules, classes: classes).Service
            .GenerateAsync(Document("Program.bas"), at, kind, createsFiles: true, CancellationToken.None);
        Assert.IsNull(answer.Refusal, answer.Refusal);
        Assert.AreEqual(3, answer.Version, "the version of the program it was made from");

        var file = Document("Foo" + (kind is GeneratedModuleKind.StandardModule ? ".bas" : ".cls"));
        Assert.AreEqual(file.LocalPath, answer.Edit!.Created.Single().LocalPath);
        var written = answer.Edit.Documents.Single();
        Assert.AreEqual(file.LocalPath, written.Uri!.LocalPath, "the created file is the one document edited");
        Assert.IsNull(written.Version, "a created file has no version");
        var edit = written.Edits.Single();
        Assert.AreEqual(default, edit.Range, "the text is written from the file's start");

        (string Name, string Source)[] allClasses = [.. Classes, .. classes ?? []];
        (string Name, string Source)[] allModules = [.. modules ?? []];
        if (kind is GeneratedModuleKind.StandardModule)
        {
            allModules = [.. allModules, ("Foo", edit.NewText)];
        }
        else
        {
            allClasses = [.. allClasses, ("Foo", edit.NewText)];
        }

        Assert.IsEmpty(await ModuleWorkspace.LoadErrorsAsync(allClasses, allModules, program), "the project compiles");
        var said = (await FindingsOfAsync(program, [.. Classes, .. classes ?? []], "Program", modules)).Select(each => each.Text).ToList();
        var appeared = (await FindingsOfAsync(program, allClasses, "Program", allModules)).Where(each => !said.Remove(each.Text) && !IsBangHint(program, each))
            .Concat(await FindingsOfAsync(program, allClasses, "Foo", allModules))
            .Where(each => !(StubCodes.Any(code => each.Text.StartsWith(code + ":", StringComparison.Ordinal)) && IsStubParameter(edit.NewText, each.Range)))
            .ToArray();
        Assert.IsEmpty(appeared, string.Join(" | ", appeared.Select(each => $"{each.Text} at {each.Range}")));
        return (edit.NewText, allClasses, allModules);
    }

    [TestMethod]
    [DataRow("    Foo.Bar 1, \"a\"", "Foo.Bar", null, "StandardModule|PredeclaredClass", DisplayName = "a qualifier: a standard module or a default instance")]
    [DataRow("    Dim p As Foo|    Set p = New Foo|    p.Label = \"x\"", "Dim p As Foo", null, "ClassModule", DisplayName = "a type and New: a class")]
    [DataRow("    Dim w As Foo", "Dim w As Foo", null, "ClassModule", DisplayName = "a type alone: a class")]
    [DataRow("    Process Foo", "Process Foo", "Public Sub Process(ByVal item As Variant)|End Sub", "PredeclaredClass",
        DisplayName = "a value: a default instance")]
    [DataRow("    Dim p As Object|    Set p = New Foo", "New Foo", "Public Sub Other()|    Foo.Reset|End Sub", "PredeclaredClass",
        DisplayName = "New in Program and a qualifier in Helper: a default instance")]
    [DataRow("    Foo.Bar", "Foo.Bar", "Private Type Foo|    Value As Long|End Type|Public Sub Other()|    Dim t As Foo|    t.Value = 1|End Sub",
        "StandardModule|PredeclaredClass", DisplayName = "a qualifier, and a Type of that name in Helper: Helper's uses are its Type's")]
    public async Task TheModulesOffered_AreTheKindsThatServeEveryUse(string body, string written, string? helper, string kinds)
    {
        var program = Program(body.Split('|'));
        var offers = await ModuleOffersAsync(Workspace(program, Helper(helper)), At(program, written, "Foo"));

        CollectionAssert.AreEqual(kinds.Split('|').Select(Enum.Parse<GeneratedModuleKind>).ToArray(), offers.Select(offer => offer.Module!.Value).ToArray());
        Assert.IsTrue(offers.All(offer => offer.Refusal is null), string.Join(" | ", offers.Select(offer => offer.Refusal)));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AStandardModule_IsCreatedWithAStubOfEachMemberItsUsesCall()
    {
        var program = Program("    Foo.Bar 1, \"a\"");
        Assert.IsNotEmpty(await ModuleWorkspace.LoadErrorsAsync(Classes, program), "the premise: the program does not compile");

        var (text, _, _) = await AssertCreatedAsync(program, At(program, "Foo.Bar", "Foo"), GeneratedModuleKind.StandardModule);

        Assert.AreEqual(ModuleWorkspace.StandardModule("Foo", "Option Explicit", "",
            "Public Sub Bar(ByVal firstValue As Long, ByVal secondValue As String)", $"    Err.Raise 5 '{Todo}", "End Sub"), text);
    }

    // a member its uses assign is a stored property: the module's state is one private record, each member read and written through its property.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(nameof(GeneratedModuleKind.StandardModule))]
    [DataRow(nameof(GeneratedModuleKind.PredeclaredClass))]
    public async Task AMemberItsUsesAssign_IsAStoredProperty_OfTheModulesInstanceState(string kind)
    {
        var program = Program("    Dim n As Long", "    Foo.Total = 3", "    n = Foo.Total", "    Debug.Print n");
        var (text, classes, modules) = await AssertCreatedAsync(program, At(program, "Foo.Total = 3", "Foo"), Enum.Parse<GeneratedModuleKind>(kind));

        StringAssert.Contains(text, "Option Explicit\r\n\r\nPrivate Type TFoo\r\n    Total As Long\r\nEnd Type\r\n\r\nPrivate this As TFoo\r\n");
        StringAssert.Contains(text, "\r\nPublic Property Get Total() As Long\r\n    Total = this.Total\r\nEnd Property\r\n");
        StringAssert.Contains(text, "\r\nPublic Property Let Total(ByVal value As Long)\r\n    this.Total = value\r\nEnd Property\r\n");
        CollectionAssert.AreEqual(new[] { "3" }, await ModuleWorkspace.RunAsync(classes, modules, program));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberItsUsesOnlyAssign_IsAStoredPropertyAll_TheSame()
    {
        var program = Program("    Foo.Flag = True");
        var (text, _, _) = await AssertCreatedAsync(program, At(program, "Foo.Flag", "Foo"), GeneratedModuleKind.StandardModule);

        StringAssert.Contains(text, "\r\nPublic Property Get Flag() As Boolean\r\n");
        StringAssert.Contains(text, "\r\nPublic Property Let Flag(ByVal value As Boolean)\r\n");
    }

    // an Enum is a Long (MS-VBAL §5.2.3.4): a stored property of one is assigned with Let, never Set.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AMemberItsUsesAssignAnEnum_IsAStoredProperty_ThatIsLet()
    {
        var program = Program("    Dim c As Colors", "    c = Green", "    Foo.Shade = c", "    Debug.Print Foo.Shade");
        var (text, classes, modules) = await AssertCreatedAsync(
            program, At(program, "Foo.Shade = c", "Foo"), GeneratedModuleKind.StandardModule, Helper("Public Enum Colors|    Red|    Green|End Enum"));

        StringAssert.Contains(text, "\r\n    Shade As Colors\r\n");
        StringAssert.Contains(text, "\r\nPublic Property Let Shade(ByVal value As Colors)\r\n    this.Shade = value\r\nEnd Property\r\n");
        Assert.IsFalse(text.Contains("Property Set", StringComparison.Ordinal), text);
        CollectionAssert.AreEqual(new[] { "1" }, await ModuleWorkspace.RunAsync(classes, modules, program));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AClassModule_IsCreatedWithoutADefaultInstance_WhereItsNameIsOnlyAType()
    {
        var program = Program("    Dim p As Foo", "    Set p = New Foo", "    p.Label = \"x\"", "    Debug.Print p.Label");
        var (text, classes, modules) = await AssertCreatedAsync(program, At(program, "Dim p As Foo", "Foo"), GeneratedModuleKind.ClassModule);

        StringAssert.Contains(text, "Attribute VB_PredeclaredId = False\r\n");
        CollectionAssert.AreEqual(new[] { "x" }, await ModuleWorkspace.RunAsync(classes, modules, program));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AClassWithADefaultInstance_ServesNewInOneModuleAndAQualifierInAnother()
    {
        var program = Program("    Dim p As Object", "    Set p = New Foo", "    p.Reset", "    Foo.Reset");
        var (text, _, _) = await AssertCreatedAsync(
            program, At(program, "Set p = New Foo", "Foo"), GeneratedModuleKind.PredeclaredClass, Helper("Public Sub Other()|    Foo.Reset|End Sub"));

        StringAssert.Contains(text, "Attribute VB_PredeclaredId = True\r\n");
        StringAssert.Contains(text, "\r\nPublic Sub Reset()\r\n");
    }

    // without Option Explicit the name is an implicit local, which RDC00128 reports: the module's members bind once it is created, which a Variant's do not.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AModule_IsCreatedForAnImplicitLocal_AndEveryUseBindsToIt()
    {
        var program = CodeActionFixture.Module(["Public Sub Main()", "    Foo.Total = 3", "    Debug.Print Foo.Total", "End Sub"]);
        var (_, classes, modules) = await AssertCreatedAsync(program, At(program, "Foo.Total = 3", "Foo"), GeneratedModuleKind.PredeclaredClass);

        CollectionAssert.AreEqual(new[] { "3" }, await ModuleWorkspace.RunAsync(classes, modules, program));
    }

    // a standard module's members are global: a member named as a function of the standard library would take its calls in another module.
    [TestMethod]
    public async Task AStandardModule_IsRefused_WhereAMemberWouldTakeANameAnotherModuleCalls()
    {
        var program = Program("    Debug.Print Foo.Left");
        var workspace = Workspace(program, Helper("Public Sub Other()|    Dim s As String|    s = \"ab\"|    Debug.Print Left(s, 1)|End Sub"));
        var at = At(program, "Foo.Left", "Foo");

        Task<GenerateFromUseAnswer> Created(GeneratedModuleKind kind)
            => workspace.Service.GenerateAsync(Document("Program.bas"), at, kind, createsFiles: true, CancellationToken.None);
        var standard = await Created(GeneratedModuleKind.StandardModule);
        var predeclared = await Created(GeneratedModuleKind.PredeclaredClass);

        Assert.IsNull(standard.Edit);
        StringAssert.Contains(standard.Refusal, "Helper", "the refusal names where the name would refer to something else");
        Assert.IsNull(predeclared.Refusal, predeclared.Refusal);
    }

    // MS-VBAL §5.4.2.20: an event is not a module, whatever the code uses the name for elsewhere.
    [TestMethod]
    [DataRow("    Foo.Bar", true, DisplayName = "where the name qualifies a member")]
    [DataRow("    RaiseEvent Foo", false, DisplayName = "where it is an event's")]
    public async Task AModule_IsOfferedForAName_ButNotWhereARaiseEventWritesIt(string written, bool isOffered)
    {
        var program = Program("    Foo.Bar", "    RaiseEvent Foo");

        var offers = await ModuleOffersAsync(Workspace(program), At(program, written, "Foo"));

        Assert.AreEqual(isOffered, offers.Length > 0);
    }

    [TestMethod]
    public async Task AModuleAClassImplements_IsRefused()
    {
        (string Name, string Source)[] shape = [("Shape", ModuleWorkspace.ClassModule("Shape", "Option Explicit", "Implements Foo"))];
        var program = Program("    Dim p As Object", "    Set p = New Foo");

        var offers = await ModuleOffersAsync(Workspace(program, classes: shape), At(program, "New Foo", "Foo"));

        Assert.IsNotEmpty(offers);
        Assert.IsTrue(offers.All(offer => offer.Refusal?.Contains("Shape", StringComparison.Ordinal) == true),
            "each is refused, naming where the class implements it: " + string.Join(" | ", offers.Select(offer => offer.Refusal)));
    }

    // a member its uses cannot write refuses the module, naming the member: none of a property's, a procedure's, or an array's shapes is written from them.
    [TestMethod]
    [DataRow("    Dim r As Record|    Foo.Data = r", "Foo.Data", "Data", DisplayName = "assigned a Type")]
    [DataRow("    Foo.Items(1) = 2", "Foo.Items", "Items", DisplayName = "assigned with an index")]
    public async Task AModuleWhoseMemberItsUsesCannotWrite_IsRefused(string body, string written, string member)
    {
        var program = Program(body.Split('|'));
        var workspace = Workspace(program, Helper("Public Type Record|    Value As Long|End Type"));
        var at = At(program, written, "Foo");

        var offers = await ModuleOffersAsync(workspace, at);
        var answer = await workspace.Service.GenerateAsync(Document("Program.bas"), at, GeneratedModuleKind.StandardModule, createsFiles: true,
            CancellationToken.None);

        Assert.IsNotEmpty(offers);
        Assert.IsTrue(offers.All(offer => offer.Refusal?.Contains($"'{member}'", StringComparison.Ordinal) == true),
            "each is refused, naming the member: " + string.Join(" | ", offers.Select(offer => offer.Refusal)));
        Assert.IsNull(answer.Edit);
        Assert.AreEqual(offers[0].Refusal, answer.Refusal);
    }

    // `Foo!Total` is `Foo.Item("Total")` (MS-VBAL §5.6.14): the class's default member, a keyed Property Get, of the type its reads give it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ABangAccess_IsTheClassesDefaultMember_AKeyedPropertyGet()
    {
        var program = Program("    Dim n As Long", "    n = Foo!Total", "    Debug.Print n");
        Assert.IsNotEmpty(await ModuleWorkspace.LoadErrorsAsync(Classes, program), "the premise: the program does not compile");

        var (text, _, _) = await AssertCreatedAsync(program, At(program, "Foo!Total", "Foo"), GeneratedModuleKind.PredeclaredClass);

        StringAssert.EndsWith(text, string.Join("\r\n", ["Option Explicit", "", "Public Property Get Item(ByVal key As String) As Long",
            "Attribute Item.VB_UserMemId = 0", $"    Err.Raise 5 '{Todo}", "End Property", ""]));
    }

    // a bang access assigned is the default member's setter: Let a value, Set an object, a Variant's included, as a member assigned is (ShapeOf).
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("    d!Key = \"x\"", "String", "Let", DisplayName = "Let a String")]
    [DataRow("    Dim v As Variant|    Set v = New Collection|    Set d!Key = v", "Object", "Set", DisplayName = "Set a Variant")]
    public async Task ABangAccessAssigned_IsTheDefaultMembersSetter_OnAClassOfAVariableDeclaredAsIt(string assignment, string type, string setter)
    {
        var program = Program(["    Dim d As Foo", "    Set d = New Foo", .. assignment.Split('|')]);
        var offers = await ModuleOffersAsync(Workspace(program), At(program, "Dim d As Foo", "Foo"));
        CollectionAssert.AreEqual(new[] { GeneratedModuleKind.ClassModule }, offers.Select(offer => offer.Module!.Value).ToArray());

        var (text, _, _) = await AssertCreatedAsync(program, At(program, "Dim d As Foo", "Foo"), GeneratedModuleKind.ClassModule);

        StringAssert.Contains(text, $"\r\nPublic Property Get Item(ByVal key As String) As {type}\r\nAttribute Item.VB_UserMemId = 0\r\n");
        StringAssert.Contains(text,
            $"\r\nPublic Property {setter} Item(ByVal key As String, ByVal value As {type})\r\n    Err.Raise 5 '{Todo}\r\nEnd Property\r\n");
    }

    // a use that writes the default member out is the same member: it takes the key a bang access passes, one String, or the module is refused.
    [TestMethod]
    public async Task ADefaultMemberWrittenOut_WithoutOneString_IsRefused()
    {
        var program = Program("    Dim n As Long", "    n = Foo!Total", "    n = Foo.Item(1, 2)");
        var offers = await ModuleOffersAsync(Workspace(program), At(program, "Foo!Total", "Foo"));

        Assert.IsNotEmpty(offers);
        Assert.IsTrue(offers.All(offer => offer.Refusal?.Contains($"'Item' at Program.bas {At(program, "Foo.Item(1, 2)", "Item").Start.Line + 1}:",
                StringComparison.Ordinal) == true),
            "each is refused, naming the use: " + string.Join(" | ", offers.Select(offer => offer.Refusal)));
    }

    // a use that writes the default member out and assigns it with its key is no call, as any member assigned with an index (ShapeOf): the default member
    // cannot be written from it, whatever its key.
    [TestMethod]
    public async Task ADefaultMemberWrittenOutAndAssigned_IsAMemberNotWritten()
    {
        var program = Program("    Dim n As Long", "    n = Foo!Total", "    Foo.Item(\"a\") = 1");
        var at = At(program, "Foo.Item(\"a\")", "Item");
        var messages = new System.Resources.ResourceManager(
            "RDCore.LanguageServer.Services.Refactoring.GenerateFromUse.GenerateFromUseMessages", typeof(GenerateFromUseService).Assembly);
        var expected = string.Format(System.Globalization.CultureInfo.CurrentUICulture,
            messages.GetString("GenerateFromUseRefusal_MemberNotWritten", System.Globalization.CultureInfo.CurrentUICulture)!,
            "Foo", "Item", $"Program.bas {at.Start.Line + 1}:{at.Start.Character + 1}");

        var offers = await ModuleOffersAsync(Workspace(program), At(program, "Foo!Total", "Foo"));

        Assert.IsNotEmpty(offers);
        Assert.IsTrue(offers.All(offer => offer.Refusal?.Contains(expected, StringComparison.Ordinal) == true),
            $"each is refused as '{expected}': " + string.Join(" | ", offers.Select(offer => offer.Refusal)));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ADefaultMemberWrittenOut_WithOneString_IsTheSameMember()
    {
        var program = Program("    Dim n As Long", "    n = Foo!Total", "    Debug.Print n", "    n = Foo.Item(\"Count\")", "    Debug.Print n");
        var (text, _, _) = await AssertCreatedAsync(program, At(program, "Foo!Total", "Foo"), GeneratedModuleKind.PredeclaredClass);

        Assert.AreEqual(1, text.Split("Property Get Item(").Length - 1, text);
    }

    // a file the project does not list is nothing of the workspace, but the edit would not create it over one.
    [TestMethod]
    public async Task AModuleWhoseFileExists_IsRefused()
    {
        var program = Program("    Foo.Bar");
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        files.AddFile(Path.Combine(Root, "Foo.bas"), new System.IO.Abstractions.TestingHelpers.MockFileData("Attribute VB_Name = \"Foo\""));

        var offers = await ModuleOffersAsync(Workspace(program, fileSystem: files), At(program, "Foo.Bar", "Foo"));

        StringAssert.Contains(offers.Single(offer => offer.Module is GeneratedModuleKind.StandardModule).Refusal, "Foo.bas");
        Assert.IsNull(offers.Single(offer => offer.Module is GeneratedModuleKind.PredeclaredClass).Refusal, "Foo.cls does not exist");
    }

    [TestMethod]
    public async Task AModuleNameLongerThan31Characters_IsRefused()
    {
        var name = new string('F', 32);
        var program = Program($"    {name}.Bar");

        var offers = await ModuleOffersAsync(Workspace(program), At(program, $"{name}.Bar", name));

        Assert.IsNotEmpty(offers);
        Assert.IsTrue(offers.All(offer => offer.Refusal?.Contains("31", StringComparison.Ordinal) == true),
            string.Join(" | ", offers.Select(offer => offer.Refusal)));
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
    [DataRow(9302, "total = 2", "total", "Declare 'total' As Long", "quickfix", "quickfix", false, DisplayName = "Variable not defined, fixes asked for")]
    [DataRow(9302, "total = 2", "total", "Declare 'total' As Long", "quickfix", "quickfix", true, DisplayName = "Variable not defined, fixes asked for, edit resolved")]
    [DataRow(9302, "total = 2", "total", "Declare 'total' As Long", RefactoringKinds.GenerateFromUse, RefactoringKinds.GenerateFromUse, false, DisplayName = "Variable not defined, refactorings asked for")]
    [DataRow(9331, "Report total", "Report", "Create Sub 'Report'", null, "quickfix", false, DisplayName = "Sub or Function not defined, everything asked for")]
    [DataRow(9331, "Report total", "Report", "Create Sub 'Report'", RefactoringKinds.GenerateFromUse, RefactoringKinds.GenerateFromUse, false, DisplayName = "Sub or Function not defined, refactorings asked for")]
    public async Task TheCompileError_IsFixedByTheCodeAction(int number, string written, string word, string title, string? only, string kind, bool resolvesEdits)
    {
        var program = Program(number == 9302 ? ["    total = 2", "    Debug.Print total"] : ["    Dim total As Long", "    Report total"]);
        var at = At(program, written, word);
        var diagnostic = CompileError(at, number);

        var handler = Handler(Workspace(program), resolvesEdits: resolvesEdits);
        var action = (await ActionsAsync(handler, only, new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character), diagnostic)).Single();
        if (resolvesEdits)
        {
            Assert.IsNull(action.Edit, "premise: the edit is made when the action is resolved");
            action = await handler.Handle(action, CancellationToken.None);
        }

        Assert.AreEqual(title, action.Title);
        Assert.AreEqual(kind, action.Kind.ToString());
        Assert.AreEqual(diagnostic, action.Diagnostics!.Single());
        Assert.AreEqual(3, action.Edit!.DocumentChanges!.Single().TextDocumentEdit!.TextDocument.Version);
    }

    // RD-VBA hosts no document: the name of a document module is reported not defined. A variable or a procedure of its name would shadow the module
    // (MS-VBAL §5.6.10): Sheet1 would be Empty, and Sheet1.TryStuff would raise 424 when it runs.
    [TestMethod]
    [DataRow(9302, "    Sheet1.TryStuff", "Sheet1.TryStuff", DisplayName = "a member of the document, qualified")]
    [DataRow(9302, "    Debug.Print Sheet1", "Sheet1", DisplayName = "its name as a value")]
    [DataRow(9331, "    Sheet1 1", "Sheet1", DisplayName = "its name called")]
    public async Task TheNameOfADocumentModule_IsNeverDeclared_ByTheCodeAction(int number, string statement, string written)
    {
        var program = Program(statement);
        var at = At(program, written, "Sheet1");
        var range = new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character);
        var workspace = Workspace(program, sheets: [("Sheet1", "Option Explicit\r\nPublic Sub TryStuff()\r\nEnd Sub\r\n")]);

        var actions = await ActionsAsync(Handler(workspace, createsFiles: true), range, CompileError(at, number));

        Assert.IsFalse(actions.Any(action => action.Title.Contains("'Sheet1'", StringComparison.Ordinal)),
            "no action names Sheet1: " + string.Join(" | ", actions.Select(action => action.Title)));
    }

    // the same use of a name that no module has is declared: only the name of a module or a type is left undeclared.
    [TestMethod]
    public async Task TheNameOfNoModule_IsDeclaredAsAVariant_WhereItsMembersAreUsed()
    {
        var program = Program("    Foo.Bar");
        var at = At(program, "Foo.Bar", "Foo");
        var range = new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character);

        var actions = await ActionsAsync(Handler(Workspace(program), createsFiles: true), range, CompileError(at, 9302));

        CollectionAssert.Contains(actions.Select(action => action.Title).ToList(), "Declare 'Foo' As Variant");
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

    // a client that has not opened the program knows no version of it: the edit it resolves is of the file as it is, as a rename's is.
    [TestMethod]
    public async Task TheCodeActionResolved_ForADocumentTheClientHasNotOpened_NamesNoVersion()
    {
        var program = Program("    total = 2", "    Debug.Print total");
        var at = At(program, "total = 2", "total");
        var workspace = Workspace(program);
        workspace.Documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(false);
        var handler = Handler(workspace, resolvesEdits: true);
        var position = new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character);
        var offered = (await ActionsAsync(handler, position, CompileError(at, 9302))).Single();

        var resolved = await handler.Handle(offered, CancellationToken.None);

        Assert.IsNull(resolved.Edit!.DocumentChanges!.Single().TextDocumentEdit!.TextDocument.Version);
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

    // a client that creates files and tells the server (TakesFileCreation): a module created is offered to it.
    [TestMethod]
    public async Task AModuleCreated_IsOfferedOnTheCompileError_AsAFileCreatedThenWritten()
    {
        var program = Program("    Foo.Bar 1, \"a\"");
        var at = At(program, "Foo.Bar", "Foo");
        var range = new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character);

        var actions = await ActionsAsync(Handler(Workspace(program), createsFiles: true), range, CompileError(at, 9302));

        var standard = actions.Single(action => action.Title == "Create standard module 'Foo'");
        Assert.IsTrue(actions.Any(action => action.Title == "Create class module 'Foo' with a default instance"));
        var changes = standard.Edit!.DocumentChanges!.ToArray();
        Assert.AreEqual(DocumentUri.From(Document("Foo.bas")), changes[0].CreateFile!.Uri, "the file is created first");
        Assert.AreEqual(DocumentUri.From(Document("Foo.bas")), changes[1].TextDocumentEdit!.TextDocument.Uri, "then written");
        Assert.IsNull(changes[1].TextDocumentEdit!.TextDocument.Version);
        Assert.HasCount(2, changes);
    }

    [TestMethod]
    public async Task AModuleCreated_IsOfferedOnRDC00128_WithoutOptionExplicit()
    {
        var program = CodeActionFixture.Module(["Public Sub Main()", "    Foo.Total = 3", "    Debug.Print Foo.Total", "End Sub"]);
        var at = At(program, "Foo.Total = 3", "Foo");
        var undeclared = CompileError(at, 0) with { Code = new RDCoreDiagnosticCode(RDCoreDiagnosticCode.CorePrefix, 128).ToString() };

        var actions = await ActionsAsync(Handler(Workspace(program), createsFiles: true),
            new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character), undeclared);

        CollectionAssert.IsSubsetOf(new[] { "Create standard module 'Foo'", "Create class module 'Foo' with a default instance" },
            actions.Where(action => action.Diagnostics?.Single() == undeclared).Select(action => action.Title).ToArray());
    }

    // the project file is the server's to update when the client says it created the file: a client that does not say so is offered it disabled.
    [TestMethod]
    public async Task AModuleCreated_IsOfferedDisabled_ToAClientThatDoesNotSayItCreatesFiles()
    {
        var program = Program("    Foo.Bar");
        var at = At(program, "Foo.Bar", "Foo");
        var range = new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character);

        var modules = (await ActionsAsync(Handler(Workspace(program), showsDisabled: true), range, CompileError(at, 9302)))
            .Where(action => action.Title.StartsWith("Create ", StringComparison.Ordinal)).ToArray();

        Assert.HasCount(2, modules);
        Assert.IsTrue(modules.All(action => action.Disabled?.Reason is { Length: > 0 } && action.Edit is null));
    }

    [TestMethod]
    public async Task AModuleCreated_IsResolvedToTheKindItWasOfferedAs()
    {
        var program = Program("    Foo.Bar");
        var at = At(program, "Foo.Bar", "Foo");
        var handler = Handler(Workspace(program), resolvesEdits: true, createsFiles: true);
        var offered = (await ActionsAsync(handler, new Range(at.Start.Line, at.Start.Character, at.Start.Line, at.Start.Character), CompileError(at, 9302)))
            .Single(action => action.Title == "Create class module 'Foo' with a default instance");

        var resolved = await handler.Handle(offered, CancellationToken.None);

        Assert.IsNull(offered.Edit);
        Assert.AreEqual(DocumentUri.From(Document("Foo.cls")), resolved.Edit!.DocumentChanges!.First().CreateFile!.Uri);
        StringAssert.Contains(resolved.Edit.DocumentChanges!.Last().TextDocumentEdit!.Edits.Single().NewText, "Attribute VB_PredeclaredId = True");
    }

    private static CodeActionHandler Handler(Fixture workspace, bool showsDisabled = false, bool resolvesEdits = false, bool createsFiles = false)
    {
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" } });
        var handler = new CodeActionHandler(
            workspace.Rename, workspace.Documents, new System.IO.Abstractions.TestingHelpers.MockFileSystem(),
            new ExtractMethodService(workspace.Rename, workspace.Parsing, options, NoEditorDiagnostics.Service()),
            new MoveMemberService(workspace.Rename, workspace.Parsing),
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
                Workspace = new WorkspaceClientCapabilities
                {
                    WorkspaceEdit = new WorkspaceEditCapability
                    {
                        DocumentChanges = true,
                        ResourceOperations = createsFiles ? new Container<ResourceOperationKind>(ResourceOperationKind.Create) : null,
                    },
                    FileOperations = new FileOperationsWorkspaceClientCapabilities { DidCreate = createsFiles },
                },
            });
        return handler;
    }

    // the generations a client is offered for a range of the program, among its code actions.
    private static Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, Range range, params Diagnostic[] diagnostics)
        => ActionsAsync(handler, RefactoringKinds.GenerateFromUse, range, diagnostics);

    // only: the kind the client asks for, none for every kind.
    private static async Task<IReadOnlyList<CodeAction>> ActionsAsync(CodeActionHandler handler, string? only, Range range, params Diagnostic[] diagnostics)
    {
        var actions = await handler.Handle(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(DocumentUri.From(Document("Program.bas"))),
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
