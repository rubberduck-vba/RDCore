using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.ExtractMethod;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using MemberKind = RDCore.SDK.Model.AST.Declarations.MemberKind;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The pre-checks of the refactorings read the language of the workspace, as <c>rdc run</c> does: what Len takes, and which statements exist, are the
/// language's to say. The extraction's analysis of a procedure and the name candidates of a rename are checked here as the language server composes them.
/// </summary>
[TestClass]
public sealed class RefactoringPrecheckLanguageTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-precheck-language-ws");

    // a class whose default member is a Long: Len of a variable of it is VB6's to accept (it measures the default member's value), and VBA's to refuse.
    private const string Counter =
        "VERSION 1.0 CLASS\r\n" +
        "BEGIN\r\n" +
        "  MultiUse = -1  'True\r\n" +
        "END\r\n" +
        "Attribute VB_Name = \"Counter\"\r\n" +
        "Public Property Get Value() As Long\r\n" +
        "Attribute Value.VB_UserMemId = 0\r\n" +
        "    Value = 42\r\n" +
        "End Property\r\n";

    private const string Standard =
        "Attribute VB_Name = \"Module1\"\r\n" +
        "Option Explicit\r\n" +
        "Public Sub RunLen()\r\n" +
        "    Dim o As Counter\r\n" +
        "    Dim n As Long\r\n" +
        "    Set o = New Counter\r\n" +
        "    n = Len(o)\r\n" +
        "End Sub\r\n" +
        "Public Sub RunPrint()\r\n" +
        "    Print \"x\"\r\n" +
        "End Sub\r\n" +
        "Public Sub Probe()\r\n" +
        "    Dim o As Counter\r\n" +
        "    Dim v As Variant\r\n" +
        "    Set o = New Counter\r\n" +
        "    v = Len(o)\r\n" +
        "    v = v\r\n" +
        "End Sub\r\n";

    // a module with a syntax error in one procedure, and a procedure of nothing but comments.
    private const string Broken =
        "Attribute VB_Name = \"Module2\"\r\n" +
        "Option Explicit\r\n" +
        "Public Sub Broken()\r\n" +
        "    Dim n As Long\r\n" +
        "    n = = 1\r\n" +
        "End Sub\r\n" +
        "Public Sub OnlyComments()\r\n" +
        "    ' nothing here\r\n" +
        "    ' nor here\r\n" +
        "End Sub\r\n";

    // a module that compiles.
    private const string Clean =
        "Attribute VB_Name = \"Module3\"\r\n" +
        "Option Explicit\r\n" +
        "Public Sub Fine()\r\n" +
        "    Dim n As Long\r\n" +
        "    n = 1\r\n" +
        "    n = n + 1\r\n" +
        "    Debug.Print n\r\n" +
        "End Sub\r\n";

    // a module that parses, with a statement that does not compile: a name that is not declared.
    private const string Undeclared =
        "Attribute VB_Name = \"Module4\"\r\n" +
        "Option Explicit\r\n" +
        "Public Sub Undeclared()\r\n" +
        "    Dim n As Long\r\n" +
        "    n = 1\r\n" +
        "    m = n + 1\r\n" +
        "End Sub\r\n";

    private static Uri Module1 => DocumentUri.From(Path.Combine(Root, "Module1.bas")).ToUri();

    private static Uri ModuleUri(string name) => DocumentUri.From(Path.Combine(Root, name + ".bas")).ToUri();

    private static readonly Dictionary<string, (RenameWorkspace.ProjectPart Part, RenameWorkspace.DocumentModule Module)> Composed = [];
    private static readonly Dictionary<string, (RenameService Rename, IParsingClientService Parsing, IOptions<SdkAppOptions> Options)> Services = [];

    // the workspace is composed once for each language, here and not in a test.
    [ClassInitialize]
    public static async Task ComposeEach(TestContext _)
    {
        foreach (var language in new[] { "vba", "vb6" })
        {
            Composed[language] = await ComposeCoreAsync(language);
        }
    }

    private static Task<(RenameWorkspace.ProjectPart Part, RenameWorkspace.DocumentModule Module)> ComposeAsync(string language)
        => Task.FromResult(Composed[language]);

    private static async Task<(RenameWorkspace.ProjectPart Part, RenameWorkspace.DocumentModule Module)> ComposeCoreAsync(string language)
    {
        var parsing = Substitute.For<IParsingClientService>();
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = language } });
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(Root);
        var all = new Dictionary<string, string> { ["Counter.cls"] = Counter, ["Module1.bas"] = Standard, ["Module2.bas"] = Broken, ["Module3.bas"] = Clean,
            ["Module4.bas"] = Undeclared }
            .Select(text => new WorkspaceDocument(text.Key, Root, text.Value, version: 1)).ToList();
        documents.GetAllDocuments().Returns(all);
        foreach (var document in all)
        {
            var uri = document.Id.Uri.ToUri();
            documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new ModuleParser().Parse(uri, document.Text)));
        }

        parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]),
                true).ProvideSymbols()]);
        var rename = new RenameService(documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries, options,
            NullLogger<RenameService>.Instance, OneProject.Registry());
        Services[language] = (rename, parsing, options);
        return (await rename.ComposeAsync(CancellationToken.None))!.DocumentOf(Module1)!.Value;
    }

    // what the extraction's pre-check finds wrong with a procedure of Module1, as the language server's analysis of it is made.
    private static async Task<VBCompileErrorId[]> ErrorsOfAsync(string language, string procedure)
    {
        var (part, module) = await ComposeAsync(language);
        var analysis = ExtractionModuleAnalysis.Of(
            module.Module, module.Source, module.Parse, part.Context.Resolver, part.Context.ScopeTree, part.Context.Language,
            part.Context.DeadTestOf(module.Parse));

        return [.. analysis.Procedure(procedure, MemberKind.Procedure)!.Model.CompileErrors.Select(error => error.VBCompileErrorId)];
    }

    [TestMethod]
    [DataRow("vb6", 0)]
    [DataRow("vba", 1)]
    public async Task TheExtractionPrecheck_OfLenOfAnObject_FollowsTheLanguageOfTheWorkspace(string language, int errors)
    {
        var found = await ErrorsOfAsync(language, "RunLen");

        CollectionAssert.AreEqual(Enumerable.Repeat(VBCompileErrorId.VariableRequired, errors).ToArray(), found);
    }

    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task TheExtractionPrecheck_OfABarePrint_FindsItUndefined_InEveryLanguageButBasic(string language)
    {
        CollectionAssert.AreEqual(new[] { VBCompileErrorId.SubOrFunctionNotDefined }, await ErrorsOfAsync(language, "RunPrint"));
    }

    // the diagnostics the editor shows for a module of the workspace: its syntax errors and the compile errors of the procedures named, as the core
    // extension makes them of the same parse and analysis.
    private static async Task<IDocumentDiagnosticsService> EditorDiagnosticsAsync(string language, Uri document, params string[] procedures)
    {
        var (part, module) = (await Services[language].Rename.ComposeAsync(CancellationToken.None))!.DocumentOf(document)!.Value;
        var analysis = ExtractionModuleAnalysis.Of(
            module.Module, module.Source, module.Parse, part.Context.Resolver, part.Context.ScopeTree, part.Context.Language,
            part.Context.DeadTestOf(module.Parse));
        var factory = new DiagnosticFactory();
        var shown = module.Parse.SyntaxErrors.Select(factory.FromVBSyntaxError).Concat(analysis.DeclarationErrors.Select(factory.FromVBCompileError)).Concat(
            procedures.SelectMany(name => analysis.Procedure(name, MemberKind.Procedure)!.Model.CompileErrors).Select(factory.FromVBCompileError)).ToArray();
        var service = Substitute.For<IDocumentDiagnosticsService>();
        service.GetPhaseAsync(document, AnalysisPhase.Static, Arg.Any<CancellationToken>()).Returns(DocumentDiagnosticsResult.Fresh(1, shown));
        return service;
    }

    private static async Task<(ExtractMethodService Service, RefactorPrepareResult Prepared, ExtractMethodAnswer Applied)> ExtractAsync(
        string language, string module, SourceRange range, params string[] proceduresWithErrors)
    {
        var (rename, parsing, options) = Services[language];
        var service = new ExtractMethodService(rename, parsing, options, await EditorDiagnosticsAsync(language, ModuleUri(module), proceduresWithErrors));
        var prepared = await service.PrepareAsync(RefactoringKinds.ExtractMethod, ModuleUri(module), range, CancellationToken.None);
        var applied = await service.ApplyAsync(RefactoringKinds.ExtractMethod, ModuleUri(module), range,
            [new RefactorAnswer { Id = ExtractMethodService.NameChoice, Value = "Show" }], [], CancellationToken.None);
        return (service, prepared, applied);
    }

    // whether the action is offered is asked on every change of the selection: it does not analyze the document for diagnostics.
    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task ExtractMethod_AskedOnlyWhetherItIsOffered_DoesNotAskForTheDiagnostics(string language)
    {
        var (rename, parsing, options) = Services[language];
        var diagnostics = await EditorDiagnosticsAsync(language, ModuleUri("Module2"));
        var line = Array.IndexOf(Broken.Split("\r\n"), "    n = = 1");

        var offered = await new ExtractMethodService(rename, parsing, options, diagnostics).PrepareOfferAsync(
            RefactoringKinds.ExtractMethod, ModuleUri("Module2"), new SourceRange(line, 0, line + 1, 0), CancellationToken.None);

        await diagnostics.DidNotReceiveWithAnyArgs().GetPhaseAsync(default!, default, default);
        CollectionAssert.DoesNotContain(offered.Notices.Select(notice => notice.Code).ToArray(), "extractMethod.doesNotCompile");
    }

    private static string CodeOf(VBCompileErrorId error)
        => RDCoreDiagnosticCode.CompilePrefix + ((int)error).ToString("00000", System.Globalization.CultureInfo.InvariantCulture);

    // the message names the code and the line, in either language: "(VBC09302, line 3)" or "(VBC09302, ligne 3)".
    private static void AssertNames(string? message, string code, int line)
        => Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(message ?? string.Empty, $@"\({code}, \p{{L}}+ {line}\)"), message);

    // the statement holds an error, so it lowers to no instruction and runs no code: the refusal names the error the editor shows for it, and its line.
    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task ExtractMethod_OfALoneBarePrint_IsRefused_NamingItsErrorAndLine(string language)
    {
        var line = Array.IndexOf(Standard.Split("\r\n"), "    Print \"x\"");

        var (_, prepared, applied) = await ExtractAsync(language, "Module1", new SourceRange(line, 0, line + 1, 0), "RunPrint");

        Assert.IsNull(applied.Edit);
        var code = CodeOf(VBCompileErrorId.SubOrFunctionNotDefined);
        StringAssert.Contains(applied.Refusal, code);
        AssertNames(applied.Refusal, code, line + 1);
        Assert.AreEqual("extractMethod.doesNotCompile", prepared.Notices.Single().Code);
        StringAssert.Contains(prepared.Notices.Single().Message, code);
    }

    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task ExtractMethod_OfASyntaxError_IsRefused_NamingItsErrorAndLine(string language)
    {
        var line = Array.IndexOf(Broken.Split("\r\n"), "    n = = 1");

        var (_, prepared, applied) = await ExtractAsync(language, "Module2", new SourceRange(line, 0, line + 1, 0));

        Assert.IsNull(applied.Edit);
        AssertNames(applied.Refusal, CodeOf(VBCompileErrorId.SyntaxError), line + 1);
        Assert.AreEqual("extractMethod.doesNotCompile", prepared.Notices.Single().Code);
    }

    // the module parses and the statement snaps: the refusal is the same, and not the verification's of the edit.
    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task ExtractMethod_OfAStatementThatDoesNotCompile_InAModuleThatParses_IsRefused_NamingItsErrorAndLine(string language)
    {
        var line = Array.IndexOf(Undeclared.Split("\r\n"), "    m = n + 1");

        var (_, prepared, applied) = await ExtractAsync(language, "Module4", new SourceRange(line, 0, line + 1, 0), "Undeclared");

        Assert.IsNull(applied.Edit);
        AssertNames(applied.Refusal, CodeOf(VBCompileErrorId.VariableNotDefined), line + 1);
        Assert.AreEqual("extractMethod.doesNotCompile", prepared.Notices.Single().Code);
    }

    // the module has an error, in another procedure: a selection that holds none of it holds no statement, and is told so.
    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task ExtractMethod_OfOnlyComments_IsStillRefusedAsHoldingNoStatement(string language)
    {
        var line = Array.IndexOf(Broken.Split("\r\n"), "    ' nothing here");

        var (_, prepared, applied) = await ExtractAsync(language, "Module2", new SourceRange(line, 0, line + 2, 0));

        Assert.IsNull(applied.Edit);
        Assert.AreEqual("extractMethod.noStatement", prepared.Notices.Single().Code);
        Assert.AreEqual(prepared.Notices.Single().Message, applied.Refusal);
    }

    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task ExtractMethod_OfCodeThatCompiles_IsStillExtracted(string language)
    {
        var line = Array.IndexOf(Clean.Split("\r\n"), "    n = 1");

        var (_, _, applied) = await ExtractAsync(language, "Module3", new SourceRange(line, 0, line + 2, 0), "Fine");

        Assert.IsNull(applied.Refusal);
        Assert.IsNotNull(applied.Edit);
    }

    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task TheRenameContext_IsWrittenIn_TheLanguageOfTheWorkspace(string language)
    {
        var (part, _) = await ComposeAsync(language);

        Assert.AreEqual(language, part.Context.Language?.Id);
    }

    // the static pass the rename's name candidates read a procedure by is the language's: the same verdict on Len of an object as the extraction's.
    [TestMethod]
    [DataRow("vb6", 0)]
    [DataRow("vba", 1)]
    public async Task TheRenameNameCandidates_OfLenOfAnObject_FollowTheLanguageOfTheWorkspace(string language, int errors)
    {
        var (part, module) = await ComposeAsync(language);
        var source = part.Context.Modules.Single(each => each.Module.AbsoluteUri == module.Module.AbsoluteUri);
        var procedure = source.Syntax.Children.OfType<RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode>()
            .Single(member => member.Name.Equals("RunLen", StringComparison.OrdinalIgnoreCase));
        var line = Array.IndexOf(Standard.Split("\r\n"), "    n = Len(o)");

        var scope = NameOccurrences.ScopeOf(part.Context, source, new SourcePosition(line, 8));
        var (model, _) = NameCandidates.Analyze(part.Context, source, procedure, scope);

        CollectionAssert.AreEqual(Enumerable.Repeat(VBCompileErrorId.VariableRequired, errors).ToArray(),
            model.CompileErrors.Select(error => error.VBCompileErrorId).ToArray());
    }

    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task TheRenameNameCandidates_OfABarePrint_FindItUndefined_InEveryLanguageButBasic(string language)
    {
        var (part, module) = await ComposeAsync(language);
        var source = part.Context.Modules.Single(each => each.Module.AbsoluteUri == module.Module.AbsoluteUri);
        var procedure = source.Syntax.Children.OfType<RDCore.SDK.Model.AST.Declarations.MemberDeclarationNode>()
            .Single(member => member.Name.Equals("RunPrint", StringComparison.OrdinalIgnoreCase));
        var line = Array.IndexOf(Standard.Split("\r\n"), "    Print \"x\"");

        var scope = NameOccurrences.ScopeOf(part.Context, source, new SourcePosition(line, 8));
        var (model, _) = NameCandidates.Analyze(part.Context, source, procedure, scope);

        CollectionAssert.AreEqual(new[] { VBCompileErrorId.SubOrFunctionNotDefined }, model.CompileErrors.Select(error => error.VBCompileErrorId).ToArray());
    }
}
