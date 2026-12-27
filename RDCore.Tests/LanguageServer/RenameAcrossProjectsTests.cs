using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.Runtime.LanguageCore.Errors;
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
/// A rename does not edit the projects that reference the one that declares the name, so one that would leave its old name in such a project is refused, and
/// the refusal names the project, the file and the place. A name that no other project uses is renamed.
/// </summary>
[TestClass]
public sealed class RenameAcrossProjectsTests
{
    private static readonly string Base = Path.Combine(Path.GetTempPath(), "rdcore-rename-across");

    // a document whose text has this does not parse.
    private const string NoTree = "<no tree>";

    private static readonly string Soundings = ModuleWorkspace.StandardModule("Soundings",
        "Public Const Deep As Long = 5",
        "Public Ticks As Long",
        "Public Type TPoint",
        "    East As Long",
        "End Type",
        "Public Enum Tone",
        "    Low = 1",
        "End Enum",
        "Public Function Depth(ByVal metres As Long) As Long",
        "    Dim total As Long",
        "    total = metres + Hidden()",
        "    GoTo Finish",
        "Finish:",
        "    Depth = total",
        "End Function",
        "Private Function Hidden() As Long",
        "End Function",
        "Public Sub Unused()",
        "End Sub");

    private static readonly string Internals = ModuleWorkspace.StandardModule("Internals", "Option Private Module", "Public Sub Inside()", "End Sub");

    private static readonly string Ship = Exposed("Ship", "Public Event Sunk()", "Public Title As String", "Public Sub Hit()", "    RaiseEvent Sunk", "End Sub");
    private static readonly string Shape = Exposed("IShape", "Public Function Area() As Double", "End Function");
    private static readonly string Board = ModuleWorkspace.ClassModule("Board",
        "Attribute VB_PredeclaredId = True", "Attribute VB_Exposed = True", "Public Sub Reset2()", "End Sub");

    private static readonly Project NavalLib = new("NavalLib", [],
        ("Soundings.bas", Soundings), ("Internals.bas", Internals), ("Ship.cls", Ship), ("IShape.cls", Shape), ("Board.cls", Board));

    private static string Exposed(string name, params string[] body)
        => ModuleWorkspace.ClassModule(name, ["Attribute VB_Creatable = True", "Attribute VB_PredeclaredId = False", "Attribute VB_Exposed = True", .. body]);

    private static string Program(params string[] body) => ModuleWorkspace.StandardModule("Program", ["Public Sub Main()", .. body, "End Sub"]);

    private static Project NavalConsole(params (string File, string Source)[] modules) => new("NavalConsole", ["NavalLib"], modules);

    // a project of the workspace: its name, the projects it references, and its modules.
    private sealed record class Project(string Name, string[] References, params (string File, string Source)[] Modules)
    {
        public string Root => Path.Combine(Base, Name);

        public Uri UriOf(string file) => DocumentUri.From(Path.Combine(Root, file)).ToUri();
    }

    // composes as the server does, and counts it.
    private sealed class CountingComposer(IReferencedProjectService inner) : IReferencedProjectService
    {
        public int Composed { get; private set; }

        public IReadOnlyList<Symbol> LibrariesOf(Uri workspaceRoot, string projectRoot, CancellationToken token = default)
            => inner.LibrariesOf(workspaceRoot, projectRoot, token);

        public IReadOnlyList<ReferencedProject> ProjectsReferencedBy(string projectRoot) => inner.ProjectsReferencedBy(projectRoot);

        public string? NameOf(string projectRoot) => inner.NameOf(projectRoot);

        public WorkspaceComposition Compose(Uri workspaceRoot, string projectRoot, IReadOnlyList<ParsedModule> modules,
            WorkspaceCompositionCache? compositions = null, CancellationToken token = default,
            IReadOnlyDictionary<string, IReadOnlyList<Symbol>>? referenced = null, bool asItIs = false)
        {
            Composed++;
            return inner.Compose(workspaceRoot, projectRoot, modules, compositions, token, referenced, asItIs);
        }
    }

    // the server's services over the projects, the first the workspace's. A document has a cached parse once it was asked for, as in the server.
    private static (RenameService Service, CountingComposer Composer, IParsingClientService Parsing) Workspace(params Project[] projects)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        var parsed = new HashSet<string>();
        WorkspaceDocument[] all =
        [
            .. projects.SelectMany(project => project.Modules.Select(module
                => new WorkspaceDocument(module.File, project.Root, module.Source, version: 1) { Projects = [project.Root] })),
        ];
        documents.WorkspaceRoot.Returns(projects[0].Root);
        documents.GetAllDocuments().Returns(all);
        documents.IsOpen(Arg.Any<TextDocumentIdentifier>()).Returns(true);
        foreach (var document in all)
        {
            var uri = document.Id.Uri.ToUri();
            var parse = document.Text.Contains(NoTree, StringComparison.Ordinal)
                ? ModuleParseResult.Failed(new SourceLocation(uri, SourceRange.Empty), "not parsed")
                : new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(document));
            documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
            parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(_ => { parsed.Add(uri.AbsoluteUri); return Task.FromResult(parse); });
            parsing.TryGetCached(uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = parse; return parsed.Contains(uri.AbsoluteUri); });
            parsing.TryGetCached(uri, document.Version, out Arg.Any<ModuleParseResult>())
                .Returns(call => { call[2] = parse; return parsed.Contains(uri.AbsoluteUri); });
        }

        RDCoreProject InfoOf(Project project) => new()
        {
            Name = project.Name,
            References = [.. project.References.Select(name => new RDCoreReference { Name = name, IsProject = true })],
        };
        var primary = Substitute.For<IProjectFileService>();
        primary.Project.Returns(new ProjectFile(projects[0].Root, InfoOf(projects[0])));
        var opened = new WorkspaceProjects(primary, new MockFileSystem());
        opened.Initialize(projects[0].Root, [.. projects.Select(project => project.Root)], []);
        foreach (var project in projects.Skip(1))
        {
            opened.Add(new WorkspaceProject(project.Root, new ProjectFile(project.Root, InfoOf(project))));
        }

        // the standard library is every project's; a reference to a project loads nothing, and keeps its place in the order.
        var libraries = Substitute.For<IReferencedLibraryService>();
        Symbol[] StandardLibraryUnder(Uri root)
            => [.. new LibrarySymbolProvider(root, ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
                .ProvideSymbols()];
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call => StandardLibraryUnder(call.Arg<Uri>()));
        libraries.SymbolsOf(Arg.Any<Uri>(), Arg.Any<RDCoreProject>()).Returns(call => StandardLibraryUnder(call.Arg<Uri>()));
        libraries.Libraries.Returns(LibrarySymbolProvider.Load(Substitute.For<ILibrarySource>(), InfoOf(projects[0]).References ?? []));
        libraries.LibrariesOf(Arg.Any<RDCoreProject>())
            .Returns(call => LibrarySymbolProvider.Load(Substitute.For<ILibrarySource>(), call.Arg<RDCoreProject>().References ?? []));

        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = projects[0].Root, Language = "vba" } });
        var composer = new CountingComposer(OneProject.Composer(documents, parsing, libraries, options, opened));
        return (new RenameService(documents, parsing, composer, libraries, options, NullLogger<RenameService>.Instance, workspaceProjects: opened), composer, parsing);
    }

    // where a word is, in the one line of a module that holds the text: zero-based, as a client sends it.
    private static Position At(string source, string line, string word)
    {
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        var index = Array.FindIndex(lines, text => text.Contains(line, StringComparison.Ordinal));
        Assert.IsGreaterThanOrEqualTo(0, index, $"'{line}' is a line of the module");
        var start = lines[index].IndexOf(line, StringComparison.Ordinal) + line.IndexOf(word, StringComparison.Ordinal);
        return new Position(index, start);
    }

    // the rename of a name of NavalLib, asked where it is declared.
    private static Task<RenameAnswer<WorkspaceEdit>> RenameAsync(RenameService service, string file, string declaration, string name, string newName = "Renamed")
        => service.RenameAsync(NavalLib.UriOf(file), At(NavalLib.Modules.Single(module => module.File == file).Source, declaration, name), newName,
            CancellationToken.None);

    // refused, with the project, and the file and the place as a client shows them.
    private static void AssertRefusedAt(RenameAnswer<WorkspaceEdit> answer, string project, string file, Position place)
    {
        Assert.IsNull(answer.Value, "the rename is refused");
        StringAssert.Contains(answer.Refusal, $"{project}, {file} {place.Line + 1}:{place.Character + 1}");
    }

    [TestMethod]
    [DataRow("Soundings.bas", "Function Depth", "Depth", "Debug.Print Soundings.Depth(1)")]
    [DataRow("Soundings.bas", "Const Deep", "Deep", "Debug.Print Deep")]
    [DataRow("Soundings.bas", "Public Ticks", "Ticks", "Soundings.Ticks = 2")]
    [DataRow("Soundings.bas", "ByVal metres", "metres", "Debug.Print Depth(metres:=1)")]
    [DataRow("Soundings.bas", "Type TPoint", "TPoint", "Dim p As TPoint")]
    [DataRow("Soundings.bas", "East As Long", "East", "Dim p As TPoint: p.East = 1")]
    [DataRow("Soundings.bas", "Enum Tone", "Tone", "Dim t As Tone")]
    [DataRow("Soundings.bas", "Low = 1", "Low", "Debug.Print Tone.Low")]
    [DataRow("Soundings.bas", "\"Soundings\"", "Soundings", "Debug.Print Soundings.Depth(1)")]
    [DataRow("Ship.cls", "\"Ship\"", "Ship", "Dim s As NavalLib.Ship")]
    [DataRow("Ship.cls", "Public Title", "Title", "Dim s As Ship: s.Title = 1")]
    [DataRow("Ship.cls", "Public Title", "Title", "Dim late As Object: Set late = New Ship: late.Title = 1")]
    [DataRow("Board.cls", "\"Board\"", "Board", "Board.Reset2")]
    [DataRow("Board.cls", "\"Board\"", "Board", "NavalLib.Board.Reset2")]
    public async Task Refused_WhereAnotherProjectUsesTheName(string file, string declaration, string name, string use)
    {
        var program = Program(use);
        var (service, _, _) = Workspace(NavalConsole(("Program.bas", program)), NavalLib);

        AssertRefusedAt(await RenameAsync(service, file, declaration, name), "NavalConsole", "Program.bas", At(program, use, name));
    }

    // MS-VBAL §5.3.1.8, §5.3.1.9: the name is a part of the procedure's.
    [TestMethod]
    [DataRow("Ship.cls", "Event Sunk", "Sunk", "Private WithEvents s As Ship", "Private Sub s_Sunk()", "s_Sunk")]
    [DataRow("IShape.cls", "Function Area", "Area", "Implements IShape", "Private Function IShape_Area() As Double", "IShape_Area")]
    public async Task Refused_WhereAProcedureOfAnotherProjectIsNamedAfterIt(
        string file, string declaration, string name, string source, string procedure, string written)
    {
        var watcher = ModuleWorkspace.ClassModule("Watcher", source, procedure, procedure.Contains("Sub") ? "End Sub" : "End Function");
        var (service, _, _) = Workspace(NavalLib, NavalConsole(("Watcher.cls", watcher)));

        AssertRefusedAt(await RenameAsync(service, file, declaration, name), "NavalConsole", "Watcher.cls", At(watcher, procedure, written));
    }

    [TestMethod]
    public async Task Refused_WhereAProjectReachesTheNameThroughAnother()
    {
        var program = Program("Debug.Print MakeShip().Title");
        var tools = new Project("Tools", ["NavalLib"], ("Yard.bas", ModuleWorkspace.StandardModule("Yard", "Public Function MakeShip() As Ship", "End Function")));
        var (service, _, _) = Workspace(NavalLib, new Project("NavalConsole", ["Tools"], ("Program.bas", program)), tools);

        AssertRefusedAt(await RenameAsync(service, "Ship.cls", "Public Title", "Title"), "NavalConsole", "Program.bas", At(program, "().Title", "Title"));
    }

    [TestMethod]
    public async Task Refused_WhereAFileWithoutATreeWritesTheName()
    {
        const string text = "Attribute VB_Name = \"Broken\"\r\n<no tree>\r\n  Call Depth(1)\r\n";
        var (service, _, _) = Workspace(NavalLib, NavalConsole(("Broken.bas", text)));

        AssertRefusedAt(await RenameAsync(service, "Soundings.bas", "Function Depth", "Depth"), "NavalConsole", "Broken.bas", new Position(2, 7));
    }

    [TestMethod]
    public async Task Refused_InTheLanguageOfTheReader()
    {
        var (service, _, _) = Workspace(NavalLib, NavalConsole(("Program.bas", Program("Debug.Print Deep"))));
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-CA");
            var answer = await RenameAsync(service, "Soundings.bas", "Const Deep", "Deep");

            StringAssert.StartsWith(answer.Refusal, "« Deep » ");
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    // a name that code of another project cannot mean is renamed, even where a file of that project that can't be read writes the same word.
    [TestMethod]
    [DataRow("Soundings.bas", "Function Hidden", "Hidden", DisplayName = "Private")]
    [DataRow("Soundings.bas", "Dim total", "total", DisplayName = "a local")]
    [DataRow("Soundings.bas", "Finish:", "Finish", DisplayName = "a label")]
    [DataRow("Internals.bas", "Sub Inside", "Inside", DisplayName = "Option Private Module")]
    public async Task Renamed_WhenTheNameIsNotOneOfAnotherProject_AndNothingIsComposedAgain(string file, string declaration, string name)
    {
        var (service, composer, _) = Workspace(NavalConsole(("Broken.bas", $"<no tree> {name}"), ("Program.bas", Program($"Debug.Print \"{name}\""))), NavalLib);

        var answer = await RenameAsync(service, file, declaration, name);

        Assert.IsNotNull(answer.Value, answer.Refusal);
        Assert.AreEqual(2, composer.Composed, "each project once, as the request composes it");
    }

    [TestMethod]
    [DataRow("Ship.cls", "\"Ship\"", "Ship", DisplayName = "the class")]
    [DataRow("Ship.cls", "Public Title", "Title", DisplayName = "its member")]
    public async Task Renamed_WhenTheOtherProjectDeclaresAClassOfTheSameNameItself(string file, string declaration, string name)
    {
        var own = ModuleWorkspace.ClassModule("Ship", "Public Title As String");
        var (service, _, _) = Workspace(
            NavalLib, NavalConsole(("Ship.cls", own), ("Program.bas", Program("Dim s As Ship", "Set s = New Ship", "s.Title = 1", "Debug.Print Deep"))));

        var answer = await RenameAsync(service, file, declaration, name);

        Assert.IsNotNull(answer.Value, answer.Refusal);
    }

    [TestMethod]
    [DataRow("Sub Unused", "Unused", "Renamed", DisplayName = "no other project uses it")]
    [DataRow("Function Depth", "Depth", "DEPTH", DisplayName = "the same name in another case")]
    public async Task Renamed_WhenNoOtherProjectWouldKeepAnOldName(string declaration, string name, string newName)
    {
        var (service, _, _) = Workspace(NavalLib, NavalConsole(("Program.bas", Program("Debug.Print Depth(1)"))));

        var answer = await RenameAsync(service, "Soundings.bas", declaration, name, newName);

        Assert.IsNotNull(answer.Value, answer.Refusal);
    }

    [TestMethod]
    public async Task Renamed_InAProjectAlone_WhichIsParsedAndComposedOnce()
    {
        var (service, composer, parsing) = Workspace(NavalLib);

        var answer = await RenameAsync(service, "Soundings.bas", "Function Depth", "Depth");

        Assert.IsNotNull(answer.Value, answer.Refusal);
        Assert.AreEqual(1, composer.Composed);
        await parsing.Received(NavalLib.Modules.Length).ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>());
    }
}
