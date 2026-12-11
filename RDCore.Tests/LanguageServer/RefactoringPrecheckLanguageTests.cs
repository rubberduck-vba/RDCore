using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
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

    private static Uri Module1 => DocumentUri.From(Path.Combine(Root, "Module1.bas")).ToUri();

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
        var all = new Dictionary<string, string> { ["Counter.cls"] = Counter, ["Module1.bas"] = Standard }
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

    // the statement holds an error, so it lowers to no instruction and runs no code: there is nothing to extract, which is said, not thrown.
    [TestMethod]
    [DataRow("vba")]
    [DataRow("vb6")]
    public async Task ExtractMethod_OfALoneBarePrint_IsRefused_NotThrown(string language)
    {
        var (rename, parsing, options) = Services[language];
        var line = Array.IndexOf(Standard.Split("\r\n"), "    Print \"x\"");

        var answer = await new ExtractMethodService(rename, parsing, options).ApplyAsync(Module1, new SourceRange(line, 0, line + 1, 0),
            [new RefactorAnswer { Id = ExtractMethodService.NameChoice, Value = "Show" }], [], CancellationToken.None);

        Assert.IsNull(answer.Edit);
        Assert.IsNotNull(answer.Refusal);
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
