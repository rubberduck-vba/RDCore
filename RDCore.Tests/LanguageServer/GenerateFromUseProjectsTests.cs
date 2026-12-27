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
    private static readonly string RootL = Path.Combine(Base, "ProjL");

    private static Uri UriOf(string root, string file) => DocumentUri.From(Path.Combine(root, file)).ToUri();

    private static string Program(params string[] body)
        => ModuleWorkspace.StandardModule("Program", ["Option Explicit", "Public Sub Main()", .. body, "End Sub"]);

    private static string UseIt(params string[] body) => ModuleWorkspace.StandardModule("UseIt", ["Option Explicit", "Public Sub Main()", .. body, "End Sub"]);

    // a factory of ProjA, which ProjB makes its objects with.
    private static readonly string Factory = ModuleWorkspace.StandardModule("Fac", "Option Explicit",
        "Public Function Make() As Foo", "    Set Make = New Foo", "End Function");

    // ProjA, the workspace's project, with its modules; and ProjB, which references it, with its one module UseIt. With ProjL's modules, ProjB references
    // ProjL too, after ProjA: a name both give ProjB is ProjA's (MS-VBAL §4.1).
    private static GenerateFromUseService Service((string File, string Source)[] projA, string useIt, (string File, string Source)[]? projL = null)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(RootA);
        WorkspaceDocument[] all =
        [
            .. projA.Select(each => new WorkspaceDocument(each.File, RootA, each.Source, version: 1) { Projects = [RootA] }),
            new("UseIt.bas", RootB, useIt, version: 1) { Projects = [RootB] },
            .. (projL ?? []).Select(each => new WorkspaceDocument(each.File, RootL, each.Source, version: 1) { Projects = [RootL] }),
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
        var infoB = new RDCoreProject
        {
            Name = "ProjB",
            References = [.. new[] { "ProjA" }.Concat(projL is null ? [] : ["ProjL"]).Select(name => new RDCoreReference { Name = name, IsProject = true })],
        };
        primary.Project.Returns(new ProjectFile(RootA, infoA));
        var projects = new WorkspaceProjects(primary, new MockFileSystem());
        projects.Initialize(RootA, [RootA, RootB, RootL], []);
        projects.Add(new WorkspaceProject(RootB, new ProjectFile(RootB, infoB)));
        if (projL is not null)
        {
            projects.Add(new WorkspaceProject(RootL, new ProjectFile(RootL, new RDCoreProject { Name = "ProjL" })));
        }

        // the standard library is every project's; a reference to a project loads nothing, and keeps its place in the order.
        var libraries = Substitute.For<IReferencedLibraryService>();
        Symbol[] StandardLibraryUnder(Uri root)
            => [.. new LibrarySymbolProvider(root, ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
                .ProvideSymbols()];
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
    [TestCategory(TestCategories.Slow)]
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

    // ProjL's standard module with a Public Bar, which ProjB calls, until ProjA gives it a Bar of its own.
    private static readonly (string File, string Source)[] ProjL =
        [("Lib.bas", ModuleWorkspace.StandardModule("Lib", "Option Explicit", "Public Sub Bar()", "End Sub"))];

    // where ProjB calls Bar, as a refusal names it.
    private static string WhereUseItCallsBar(string useIt)
    {
        var at = At(useIt, "    Bar", "Bar");
        return $"UseIt.bas {at.Start.Line + 1}:{at.Start.Character + 1}";
    }

    // the members of a standard module are names of a project that references its project: ProjB's Bar would be ProjA's new Foo.Bar, ahead of ProjL's.
    // A class with a default instance that ProjB does not use is private, and names nothing there.
    [TestMethod]
    public async Task AStandardModuleWhoseMemberAReferencingProjectNamesAsAnothers_IsRefused_ThePrivateClassIsNot()
    {
        var program = Program("    Foo.Bar");
        var useIt = UseIt("    Bar");
        var service = Service([("Program.bas", program)], useIt, ProjL);

        var standard = await service.GenerateAsync(
            UriOf(RootA, "Program.bas"), At(program, "Foo.Bar", "Foo"), GeneratedModuleKind.StandardModule, createsFiles: true, CancellationToken.None);
        var predeclared = await service.GenerateAsync(
            UriOf(RootA, "Program.bas"), At(program, "Foo.Bar", "Foo"), GeneratedModuleKind.PredeclaredClass, createsFiles: true, CancellationToken.None);

        StringAssert.Contains(standard.Refusal, WhereUseItCallsBar(useIt), "the standard module would take ProjB's call");
        Assert.IsNull(predeclared.Refusal, predeclared.Refusal);
    }

    // S8's own edit: a procedure written Public in a standard module of ProjA is a name of ProjB too.
    [TestMethod]
    public async Task AProcedureWrittenPublic_WhoseNameAReferencingProjectGivesAnother_IsRefused()
    {
        var program = Program("    Bar");
        var helper = ModuleWorkspace.StandardModule("Helper", "Option Explicit", "Public Sub Other()", "    Bar", "End Sub");
        var useIt = UseIt("    Bar");

        var answer = await Service([("Program.bas", program), ("Helper.bas", helper)], useIt, ProjL)
            .GenerateAsync(UriOf(RootA, "Program.bas"), At(program, "    Bar", "Bar"), module: null, createsFiles: true, CancellationToken.None);

        StringAssert.Contains(answer.Refusal, WhereUseItCallsBar(useIt), "the Public Sub Bar would take ProjB's call");
    }

    // the start of the refusal of a module or procedure, named, that would leave a module with a compile error it does not have; the error follows.
    private static string NewCompileErrorOf(string name)
    {
        var messages = new System.Resources.ResourceManager(
            "RDCore.LanguageServer.Services.Refactoring.GenerateFromUse.GenerateFromUseMessages", typeof(GenerateFromUseService).Assembly);
        var format = messages.GetString("GenerateFromUseVerification_NewCompileError", System.Globalization.CultureInfo.CurrentUICulture)!;
        return string.Format(System.Globalization.CultureInfo.CurrentUICulture, format, name, name, "");
    }

    // a member of a standard module is global wherever its project is seen: a call of Bar with an argument that named nothing, in the project or in one
    // that references it, calls Foo's Bar(), a compile error. A module that does not write Foo is checked too. A class's Bar is not global.
    [TestMethod]
    [DataRow(true, DisplayName = "in a referencing project")]
    [DataRow(false, DisplayName = "in the module's own project")]
    public async Task AStandardModuleWhoseMemberAModuleCallsAsAnother_IsRefused_ThePrivateClassIsNot(bool referencing)
    {
        var program = Program("    Foo.Bar");
        var other = ModuleWorkspace.StandardModule("Other", "Option Explicit", "Public Sub Run()", "    Bar 1", "End Sub");
        var service = referencing
            ? Service([("Program.bas", program)], UseIt("    Bar 1"))
            : Service([("Program.bas", program), ("Other.bas", other)], UseIt("    Debug.Print 1"));

        var standard = await service.GenerateAsync(
            UriOf(RootA, "Program.bas"), At(program, "Foo.Bar", "Foo"), GeneratedModuleKind.StandardModule, createsFiles: true, CancellationToken.None);
        var predeclared = await service.GenerateAsync(
            UriOf(RootA, "Program.bas"), At(program, "Foo.Bar", "Foo"), GeneratedModuleKind.PredeclaredClass, createsFiles: true, CancellationToken.None);

        Assert.IsNotNull(standard.Refusal, "the standard module's Bar() would take the call with an argument");
        StringAssert.StartsWith(standard.Refusal, NewCompileErrorOf("Foo"));
        Assert.IsNull(predeclared.Refusal, predeclared.Refusal);
    }

    // a member written in a standard module the code has is global as well: a call of Pack with an argument that named nothing, in the project or in one
    // that references it, would call the Pack() the edit writes, a compile error.
    [TestMethod]
    [DataRow(true, DisplayName = "in a referencing project")]
    [DataRow(false, DisplayName = "in the module's own project")]
    public async Task AMemberWrittenInAStandardModule_ThatAModuleCallsAsAnother_IsRefused(bool referencing)
    {
        var program = Program("    Helper.Pack");
        var helper = ModuleWorkspace.StandardModule("Helper", "Option Explicit");
        var other = ModuleWorkspace.StandardModule("Other", "Option Explicit", "Public Sub Run()", "    Pack 1", "End Sub");
        var service = referencing
            ? Service([("Program.bas", program), ("Helper.bas", helper)], UseIt("    Pack 1"))
            : Service([("Program.bas", program), ("Helper.bas", helper), ("Other.bas", other)], UseIt("    Debug.Print 1"));

        var answer = await service.GenerateAsync(
            UriOf(RootA, "Program.bas"), At(program, "Helper.Pack", "Pack"), module: null, createsFiles: true, CancellationToken.None);

        Assert.IsNotNull(answer.Refusal, "the Public Sub Pack() would take the call with an argument");
        StringAssert.StartsWith(answer.Refusal, NewCompileErrorOf("Pack"));
    }

    // S8's own edit: a procedure written Public, since two modules call it, is a name of the projects that reference its project.
    [TestMethod]
    public async Task AProcedureWrittenPublic_ThatAReferencingProjectCallsAsAnother_IsRefused()
    {
        var program = Program("    Bar");
        var helper = ModuleWorkspace.StandardModule("Helper", "Option Explicit", "Public Sub Other()", "    Bar", "End Sub");
        var useIt = UseIt("    Bar 1");

        var answer = await Service([("Program.bas", program), ("Helper.bas", helper)], useIt)
            .GenerateAsync(UriOf(RootA, "Program.bas"), At(program, "    Bar", "Bar"), module: null, createsFiles: true, CancellationToken.None);

        Assert.IsNotNull(answer.Refusal, "the Public Sub Bar() would take ProjB's call with an argument");
        StringAssert.StartsWith(answer.Refusal, NewCompileErrorOf("Bar"));
    }

    // observed in Excel: New of a class of a referenced VBA project is a compile error, Invalid use of New keyword.
    [TestMethod]
    [DataRow("    Dim p As Foo|    Set p = New Foo", "New Foo", "New", DisplayName = "Set to New: at New")]
    [DataRow("    Dim p As New Foo", "As New Foo", "As", DisplayName = "As New: at its As clause")]
    [DataRow("    Dim p As Object|    Set p = New ProjA.Foo", "New ProjA.Foo", "New", DisplayName = "Set to New, qualified with its project: at New")]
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
