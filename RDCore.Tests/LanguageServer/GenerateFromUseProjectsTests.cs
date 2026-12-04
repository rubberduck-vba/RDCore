using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.GenerateFromUse;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// RD-VBAL §2.4.4.6: a module created from the uses of its name is created from the uses of the projects of the workspace that reference its project too.
/// A class one of them uses is exposed to it, and is no creatable class, which a VBA project has none of: a project that makes one with <c>New</c> refuses
/// it (oracle xproj-default-instance, vb-creatable). Each class created runs in <c>rdc run</c> of the referencing project.
/// </summary>
[TestClass]
public sealed class GenerateFromUseProjectsTests
{
    private static readonly string Base = Path.Combine(Path.GetTempPath(), "rdcore-generatefromuse-projects");
    private static readonly string RootA = Path.Combine(Base, "ProjA");
    private static readonly string RootB = Path.Combine(Base, "ProjB");

    private static Uri UriOf(string root, string file) => DocumentUri.From(Path.Combine(root, file)).ToUri();

    private static string Program(params string[] body)
        => ModuleWorkspace.StandardModule("Program", ["Option Explicit", "Public Sub Main()", .. body, "End Sub"]);

    private static string UseIt(params string[] body) => ModuleWorkspace.StandardModule("UseIt", ["Option Explicit", "Public Sub Main()", .. body, "End Sub"]);

    // a factory of ProjA, which ProjB makes its objects with.
    private static readonly string Factory = ModuleWorkspace.StandardModule("Fac", "Option Explicit",
        "Public Function Make() As Foo", "    Set Make = New Foo", "End Function");

    // ProjA, the workspace's project, with its modules; and ProjB, which references it, with its one module UseIt.
    private static GenerateFromUseService Service((string File, string Source)[] projA, string useIt)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(RootA);
        WorkspaceDocument[] all =
        [
            .. projA.Select(each => new WorkspaceDocument(each.File, RootA, each.Source, version: 1) { Projects = [RootA] }),
            new("UseIt.bas", RootB, useIt, version: 1) { Projects = [RootB] },
        ];
        documents.GetAllDocuments().Returns(all);
        documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var document in all)
        {
            var uri = document.Id.Uri.ToUri();
            var parse = new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(document));
            documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(Task.FromResult(parse));
            parsing.TryGetCached(uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = parse; return true; });
            parsing.TryGetCached(uri, document.Version, out Arg.Any<ModuleParseResult>()).Returns(call => { call[2] = parse; return true; });
        }

        parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));

        var primary = Substitute.For<IProjectFileService>();
        var infoA = new RDCoreProject { Name = "ProjA" };
        var infoB = new RDCoreProject { Name = "ProjB", References = [new RDCoreReference { Name = "ProjA", IsProject = true }] };
        primary.Project.Returns(new ProjectFile(RootA, infoA));
        var projects = new WorkspaceProjects(primary);
        projects.Initialize(RootA, [RootA, RootB], []);
        projects.Add(new WorkspaceProject(RootB, new ProjectFile(RootB, infoB)));

        // the standard library is every project's; a reference to a project loads nothing, and keeps its place in the order.
        var libraries = Substitute.For<IReferencedLibraryService>();
        Symbol[] StandardLibraryUnder(Uri root)
            => [.. new LibrarySymbolProvider(root, ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName])).ProvideSymbols()];
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => StandardLibraryUnder(call.Arg<Uri>()));
        libraries.SymbolsOf(Arg.Any<Uri>(), Arg.Any<RDCoreProject>()).Returns(call => StandardLibraryUnder(call.Arg<Uri>()));
        libraries.Libraries.Returns(LibrarySymbolProvider.Load(Substitute.For<ILibrarySource>(), []));
        libraries.LibrariesOf(Arg.Any<RDCoreProject>())
            .Returns(call => LibrarySymbolProvider.Load(Substitute.For<ILibrarySource>(), call.Arg<RDCoreProject>().References ?? []));

        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = RootA, Language = "vba" } });
        var rename = new RenameService(documents, parsing, OneProject.Composer(documents, parsing, libraries, options, projects), libraries, options,
            NullLogger<RenameService>.Instance, workspaceProjects: projects);
        return new GenerateFromUseService(rename, parsing, new MockFileSystem());
    }

    // where a word is, in the one line of a module that holds the text.
    private static SourceRange At(string module, string written, string word)
    {
        var lines = module.ReplaceLineEndings("\n").Split('\n');
        var line = Array.FindIndex(lines, text => text.Contains(written, StringComparison.Ordinal));
        var character = lines[line].IndexOf(written, StringComparison.Ordinal) + System.Text.RegularExpressions.Regex.Match(written, $@"\b{word}\b").Index;
        return new SourceRange(line, character, line, character + word.Length);
    }

    // the class created at the program's use of Foo, of a kind: its text.
    private static async Task<string> CreatedAsync(GenerateFromUseService service, string program, string written, GeneratedModuleKind kind)
    {
        var answer = await service.GenerateAsync(UriOf(RootA, "Program.bas"), At(program, written, "Foo"), kind, createsFiles: true, CancellationToken.None);
        Assert.IsNull(answer.Refusal, answer.Refusal);
        return answer.Edit!.Documents.Single().Edits.Single().NewText;
    }

    // rdc run of ProjB, which references ProjA: the lines it prints.
    private static async Task<string[]> RunProjBAsync((string File, string Source)[] projA, string useIt)
    {
        var fileSystem = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(fileSystem, Base, ["ProjA", "ProjB"],
            ("ProjA", "ProjA", [], projA), ("ProjB", "ProjB", ["ProjA"], [("UseIt.bas", useIt)]));
        var (exit, output, error) = await ReferencedProjectRunTests.RunAsync(fileSystem, RootB);
        Assert.AreEqual(0, exit, error + string.Join("|", output));
        return output;
    }

    // oracle xproj-default-instance C01, C02: a referencing project declares a variable of the class, written with its project's name or not.
    [TestMethod]
    [DataRow("Foo", DisplayName = "As Foo")]
    [DataRow("ProjA.Foo", DisplayName = "As ProjA.Foo")]
    public async Task AClassAReferencingProjectUses_IsExposedToIt_NotCreatable_WithTheMembersItsUsesCall(string declared)
    {
        var program = Program("    Dim f As Foo", "    Set f = New Foo", "    Debug.Print TypeName(f)");
        var useIt = UseIt($"    Dim w As {declared}", "    Set w = Make()", "    w.Total = 5", "    Debug.Print w.Total");

        var text = await CreatedAsync(Service([("Program.bas", program), ("Fac.bas", Factory)], useIt), program, "Dim f As Foo",
            GeneratedModuleKind.ClassModule);

        StringAssert.Contains(text, "Attribute VB_Creatable = False");
        StringAssert.Contains(text, "Attribute VB_Exposed = True");
        CollectionAssert.AreEqual(new[] { "5" }, await RunProjBAsync([("Program.bas", program), ("Fac.bas", Factory), ("Foo.cls", text)], useIt),
            "ProjB sees the class, and its member Total, which only ProjB uses");
    }

    // oracle xproj-default-instance D01, D04: a referencing project uses the default instance of an exposed class.
    [TestMethod]
    public async Task ADefaultInstanceAReferencingProjectUses_IsOfAnExposedClass()
    {
        var program = Program("    Dim w As Foo", "    Debug.Print TypeName(w)");
        var useIt = UseIt("    Foo.Total = 3", "    Debug.Print Foo.Total");
        var service = Service([("Program.bas", program)], useIt);

        var offered = await service.OfferAsync(UriOf(RootA, "Program.bas"), At(program, "Dim w As Foo", "Foo"), createsFiles: true, CancellationToken.None);
        var text = await CreatedAsync(service, program, "Dim w As Foo", GeneratedModuleKind.PredeclaredClass);

        CollectionAssert.AreEqual(new GeneratedModuleKind?[] { GeneratedModuleKind.PredeclaredClass }, offered.Select(offer => offer.Module).ToArray(),
            "a qualifier in ProjB and a type in ProjA: a default instance");
        StringAssert.Contains(text, "Attribute VB_PredeclaredId = True");
        StringAssert.Contains(text, "Attribute VB_Exposed = True");
        CollectionAssert.AreEqual(new[] { "3" }, await RunProjBAsync([("Program.bas", program), ("Foo.cls", text)], useIt));
    }

    // oracle vb-creatable XPROJ: New of a class of a referenced VBA project is a compile error, Invalid use of New keyword.
    [TestMethod]
    [DataRow("    Dim p As Foo|    Set p = New Foo", "New Foo", "New", DisplayName = "Set to New: at New")]
    [DataRow("    Dim p As New Foo", "As New Foo", "As", DisplayName = "As New: at its As clause")]
    public async Task AClassAReferencingProjectMakesWithNew_IsRefused_WhereItMakesIt(string body, string written, string word)
    {
        var program = Program("    Dim f As Foo", "    Debug.Print TypeName(f)");
        var useIt = UseIt(body.Split('|'));

        var offered = await Service([("Program.bas", program)], useIt)
            .OfferAsync(UriOf(RootA, "Program.bas"), At(program, "Dim f As Foo", "Foo"), createsFiles: true, CancellationToken.None);

        var at = At(useIt, written, word);
        var where = $"UseIt.bas {at.Start.Line + 1}:{at.Start.Character + 1}";
        Assert.IsNotEmpty(offered);
        Assert.IsTrue(offered.All(offer => offer.Refusal?.Contains(where, StringComparison.Ordinal) == true),
            $"each class is refused at {where}: " + string.Join(" | ", offered.Select(offer => offer.Refusal)));
    }
}
