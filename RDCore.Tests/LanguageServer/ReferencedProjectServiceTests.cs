using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Completion;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A project of the workspace binds its names among the names each project of the workspace it references gives it: that project's public names, at the
/// precedence of the reference (MS-VBAL §4.1, §5.2.3).
/// </summary>
[TestClass]
public sealed class ReferencedProjectServiceTests
{
    private static readonly string ConsoleRoot =Path.Combine(Path.GetTempPath(), "rdcore-referenced-projects", "NavalConsole");
    private static readonly string Lib = Path.Combine(Path.GetTempPath(), "rdcore-referenced-projects", "NavalLib");

    private readonly IWorkspaceProjects _projects = Substitute.For<IWorkspaceProjects>();
    private readonly IReferencedLibraryService _libraries = Substitute.For<IReferencedLibraryService>();
    private readonly List<(WorkspaceDocument Document, ModuleParseResult Parse)> _modules = [];
    private readonly Symbol[] _own = [];

    public ReferencedProjectServiceTests()
    {
        Add(ConsoleRoot, "Program.bas", "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nEnd Sub\r\n");
        Add(Lib, "Grid.bas", "Attribute VB_Name = \"Grid\"\r\nPublic Sub PlaceShip()\r\nEnd Sub\r\nPrivate Sub Clear()\r\nEnd Sub\r\n");
        Add(Lib, "Internals.bas", "Attribute VB_Name = \"Internals\"\r\nOption Private Module\r\nPublic Sub Reset()\r\nEnd Sub\r\n");
        ProjectsAre(Project(ConsoleRoot, "NavalConsole", "NavalLib"), Project(Lib, "NavalLib"));

        _libraries.SymbolsUnder(default!).ReturnsForAnyArgs(_own);
        _libraries.SymbolsOf(default!, default!).ReturnsForAnyArgs(Array.Empty<Symbol>());
        _libraries.LibrariesOf(default!).ReturnsForAnyArgs(call => Load((RDCoreProject)call[0]));
    }

    private void Add(string root, string file, string source)
    {
        var document = new WorkspaceDocument(file, root, source) { Projects = [root] };
        _modules.Add((document, new ModuleParser().Parse(document.Id.Uri.ToUri(), source)));
    }

    private static WorkspaceProject Project(string root, string name, params string[] references)
        => new(root, new ProjectFile(root, new RDCoreProject
        {
            Name = name,
            References = [.. references.Select(reference => new RDCoreReference { Name = reference, IsProject = true })],
        }));

    private void ProjectsAre(params WorkspaceProject[] projects)
    {
        _projects.Projects.Returns(projects);
        _libraries.Libraries.Returns(Load(projects[0].Project.ProjectInfo));
    }

    // a reference to a project loads nothing: it keeps its place in the order.
    private static ReferencedLibraries Load(RDCoreProject project) => LibrarySymbolProvider.Load(Substitute.For<ILibrarySource>(), project.References ?? []);

    private ReferencedProjectService Sut()
    {
        var (documents, parsing) = Services();
        return Sut(documents, parsing);
    }

    private ReferencedProjectService Sut(IWorkspaceDocumentService documents, IParsingClientService parsing)
        => new(_libraries, _projects, documents, parsing, new IntrinsicSymbolResolver(), Microsoft.Extensions.Options.Options.Create(new SdkAppOptions()));

    // the documents of the workspace, and their parses.
    private (IWorkspaceDocumentService Documents, IParsingClientService Parsing) Services()
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(ConsoleRoot);
        documents.GetAllDocuments().Returns(_ => _modules.Select(module => module.Document).ToList());

        var parsing = Substitute.For<IParsingClientService>();
        parsing.TryGetCached(Arg.Any<Uri>(), out Arg.Any<ModuleParseResult>()).Returns(call =>
        {
            var uri = ((Uri)call[0]).AbsoluteUri;
            var parse = _modules.FirstOrDefault(module => module.Document.Id.Uri.ToUri().AbsoluteUri == uri).Parse;
            call[1] = parse;
            return parse is not null;
        });
        parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<string>())));
        parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(call => Task.FromResult(
            _modules.Single(module => module.Document.Id.Uri.ToUri().AbsoluteUri == call.Arg<Uri>().AbsoluteUri).Parse));

        return (documents, parsing);
    }

    private static string[] NamesOf(IEnumerable<Symbol> symbols, string library)
        => [.. symbols.Where(symbol => symbol.GetProperty(SymbolProperties.Library) == library).Select(symbol => symbol.Name)];

    [TestMethod]
    public void TheNamesOfAProjectTheProjectReferences_AreAmongItsLibraries_AtThePrecedenceOfTheReference()
    {
        var symbols = Sut().LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot);

        CollectionAssert.AreEquivalent(new[] { "NavalLib", "Grid", "PlaceShip" }, NamesOf(symbols, "NavalLib"));
        Assert.IsTrue(symbols.Where(symbol => symbol.GetProperty(SymbolProperties.Library) == "NavalLib")
            .All(symbol => symbol.GetProperty(SymbolProperties.LibraryPriority) == 1));
        Assert.AreEqual(SymbolUri.Root(ConsoleRoot).AbsoluteUri, symbols.OfType<VBProjectSymbol>().Single().WorkspaceRoot.AbsoluteUri,
            "the project is named in the one referencing it");
    }

    // RD-VBAL §2.2.3.2: a project referenced twice is one, as the run has it: its names are the project's, once each.
    [TestMethod]
    public void AProjectTheProjectReferencesTwice_GivesItsNamesOnce()
    {
        ProjectsAre(Project(ConsoleRoot, "NavalConsole", "NavalLib", "NavalLib"), Project(Lib, "NavalLib"));

        var names = NamesOf(Sut().LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot), "NavalLib");

        CollectionAssert.AreEquivalent(new[] { "NavalLib", "Grid", "PlaceShip" }, names);
    }

    // MS-VBAL §4.1: a project named as the standard library, which is referenced before every reference and has no precedence among them, gives no names;
    // the run gives none either (ReferencedProjectRunTests).
    [TestMethod]
    public void AProjectNamedAsTheStandardLibrary_GivesTheProjectThatReferencesItNoNames()
    {
        ProjectsAre(Project(ConsoleRoot, "NavalConsole", "VBA"), Project(Lib, "VBA"));

        var symbols = Sut().LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot);

        Assert.IsEmpty(NamesOf(symbols, "VBA"));
        Assert.IsEmpty(Sut().ProjectsReferencedBy(ConsoleRoot));
    }

    private const string Board = "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"Board\"\r\n"
        + "Attribute VB_GlobalNameSpace = False\r\nAttribute VB_Creatable = False\r\nAttribute VB_PredeclaredId = True\r\nAttribute VB_Exposed = True\r\n"
        + "Public Sub Reset()\r\nEnd Sub\r\n";

    // an exposed class whose VB_PredeclaredId is True: its default instance is a name of the referencing project, beside the class.
    [TestMethod]
    public void TheDefaultInstanceOfAnExposedPredeclaredClass_IsANameOfTheReferencingProject()
    {
        Add(Lib, "Board.cls", Board);

        var symbols = Sut().LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot);

        var instance = symbols.OfType<VBPredeclaredInstanceSymbol>().Single();
        Assert.AreEqual("Board", instance.Name);
        Assert.AreEqual("NavalLib", instance.GetProperty(SymbolProperties.Library));
        Assert.AreEqual(1, instance.GetProperty(SymbolProperties.LibraryPriority));
        Assert.AreEqual(SymbolUri.Member(SymbolUri.Root(Lib), "Board").AbsoluteUri, instance.ClassModule.Uri.AbsoluteUri);
        CollectionAssert.AreEquivalent(new[] { "NavalLib", "Grid", "PlaceShip", "Board", "Board", "Reset" }, NamesOf(symbols, "NavalLib"));
    }

    [TestMethod]
    public void AProjectThatReferencesNoProject_IsBoundAmongItsLibraries()
    {
        var symbols = Sut().LibrariesOf(SymbolUri.Root(Lib), Lib);

        Assert.IsEmpty(symbols);
        _libraries.Received().SymbolsOf(Arg.Any<Uri>(), Arg.Is<RDCoreProject>(project => project.Name == "NavalLib"));
    }

    [TestMethod]
    public void TheList_IsTheSameOne_ForAsLongAsWhatItIsMadeOfIs()
    {
        var sut = Sut();

        Assert.AreSame(sut.LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot), sut.LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot));
    }

    [TestMethod]
    public void AModuleTheReferencedProjectChanged_IsWhatItsNamesAre()
    {
        var sut = Sut();
        var before = sut.LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot);
        _modules.RemoveAt(1);
        Add(Lib, "Grid.bas", "Attribute VB_Name = \"Grid\"\r\nPublic Sub Sink()\r\nEnd Sub\r\n");

        var after = sut.LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot);

        Assert.AreNotSame(before, after);
        CollectionAssert.AreEquivalent(new[] { "NavalLib", "Grid", "Sink" }, NamesOf(after, "NavalLib"));
    }

    [TestMethod]
    public void ANameTwoProjectsShare_NamesNeither()
    {
        var other = Path.Combine(Path.GetTempPath(), "rdcore-referenced-projects", "NavalLib2");
        ProjectsAre(Project(ConsoleRoot, "NavalConsole", "NavalLib"), Project(Lib, "NavalLib"), Project(other, "NavalLib"));

        Assert.IsEmpty(NamesOf(Sut().LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot), "NavalLib"));
    }

    // MS-VBAL §2.2: LongPtr is Long in a 32-bit environment and LongLong in a 64-bit one, so the library's declarations
    // are read for the pointer width of the environment the project is composed for.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ALibraryDeclarationOfTypeLongPtr_IsOfThePointerWidthOfTheEnvironmentTheProjectIsComposedFor(bool is64Bit)
    {
        var (documents, parsing) = Services();
        var sut = new ReferencedProjectService(_libraries, _projects, documents, parsing, new IntrinsicSymbolResolver(is64Bit),
            Microsoft.Extensions.Options.Options.Create(new SdkAppOptions { Environment = new SdkEnvironmentOptions { Is64Bit = is64Bit } }));
        var main = _modules.Single(module => module.Document.Name == "Program");
        var modules = new[] { new ParsedModule(main.Document.Id.Uri.ToUri(), "Program", ModuleType.StdModule, main.Parse) };

        var composition = sut.Compose(SymbolUri.Root(ConsoleRoot), ConsoleRoot, modules);

        var clngptr = composition.Symbols!.OfType<VBFunctionMemberSymbol>().Single(symbol => symbol.Name == "CLngPtr");
        Assert.AreEqual(is64Bit ? VBLongPtrType_x64.TypeInfo : VBLongPtrType_x86.TypeInfo, clngptr.ResolvedType);
    }

    [TestMethod]
    public void ACircularReference_GivesTheNamesOfTheProjectsBeforeTheReferenceThatClosesIt()
    {
        ProjectsAre(Project(ConsoleRoot, "NavalConsole", "NavalLib"), Project(Lib, "NavalLib", "NavalConsole"));

        var symbols = Sut().LibrariesOf(SymbolUri.Root(ConsoleRoot), ConsoleRoot);

        CollectionAssert.AreEquivalent(new[] { "NavalLib", "Grid", "PlaceShip" }, NamesOf(symbols, "NavalLib"));
        Assert.IsEmpty(NamesOf(symbols, "NavalConsole"));
    }

    // MS-VBAL §5.3.1.1: a Friend member is accessible within its project only. After the dot, an object of a class of the project referenced offers its
    // Public members, and neither its Friend members nor its Private ones.
    [TestMethod]
    public async Task AnObjectOfAReferencedProjectsClass_AfterItsDot_OffersNoFriendMember()
    {
        Add(Lib, "Crew.cls", "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"Crew\"\r\n"
            + "Attribute VB_GlobalNameSpace = False\r\nAttribute VB_Creatable = False\r\nAttribute VB_PredeclaredId = False\r\n"
            + "Attribute VB_Exposed = True\r\nFriend Sub Promote()\r\nEnd Sub\r\nFriend Property Get Rank() As Long\r\nEnd Property\r\n"
            + "Public Sub Muster()\r\nEnd Sub\r\nPrivate Sub Hide()\r\nEnd Sub\r\n");
        var (documents, parsing) = Services();
        var options = Microsoft.Extensions.Options.Options.Create(new SdkAppOptions
        {
            Workspace = new SdkWorkspaceOptions { WorkspaceUri = ConsoleRoot, Language = "vba" },
        });
        var completion = new CompletionService(documents, parsing, Sut(documents, parsing), _libraries, Substitute.For<ILibrarySource>(),
            new ClientVerbRegistry(), options, NullLogger<CompletionService>.Instance, _projects);
        const string Source = "Attribute VB_Name = \"Main\"\r\nPublic Sub Run()\r\n    Dim c As Crew\r\n    Debug.Print c.\r\nEnd Sub\r\n";

        var list = await completion.CompleteFragmentAsync("Main", Source, new Position(3, 18), CancellationToken.None);

        var labels = list.Items.Select(item => item.Label).ToArray();
        CollectionAssert.AreEquivalent(new[] { "Muster" }, labels, string.Join(", ", labels));
    }

    // hover, go to definition, references and rename ask the workspace the rename service composes: a project's names are bound in it among what the project
    // references, as completion and the host's analysis bind them, the projects of the workspace among them.
    [TestMethod]
    public async Task AProcedureOfAReferencedProject_IsHovered_InTheWorkspaceNavigationComposes()
    {
        Add(ConsoleRoot, "Fleet.bas", "Attribute VB_Name = \"Fleet\"\r\nPublic Sub Deploy()\r\n    Grid.PlaceShip\r\nEnd Sub\r\n");
        var (workspace, fleet) = await ComposeFleetAsync();

        var hover = workspace.Hover(fleet, new Position(2, 11));

        Assert.IsNotNull(hover, "PlaceShip is a Public Sub of NavalLib's Grid, which NavalConsole references");
        StringAssert.Contains(hover.Value.Hover.Declaration, "PlaceShip");
    }

    // MS-VBAL §5.2.4.1.2: the name of a class with a default instance means the class where a type is named, and the instance where a value is.
    [TestMethod]
    [DataRow(2, DisplayName = "asked where a type is named")]
    [DataRow(3, DisplayName = "asked at the default instance")]
    public async Task TheReferencesOfAPredeclaredClassOfAReferencedProject_AreItsUsesAsATypeAndAsAValue(int line)
    {
        Add(Lib, "Board.cls", Board);
        Add(ConsoleRoot, "Fleet.bas", "Attribute VB_Name = \"Fleet\"\r\nPublic Sub Deploy()\r\n    Dim b As Board\r\n    Board.Reset\r\nEnd Sub\r\n");
        var (workspace, fleet) = await ComposeFleetAsync();

        var (locations, _) = workspace.References(fleet, new Position(line, line == 2 ? 14 : 6), includeDeclaration: true);

        CollectionAssert.AreEqual(
            new[] { "Fleet.bas (2,13)", "Fleet.bas (3,4)" },
            locations.Select(each => $"{Path.GetFileName(each.Uri.GetFileSystemPath())} ({each.Range.Start.Line},{each.Range.Start.Character})").ToArray());
    }

    // the workspace the rename service composes, and the document of its Fleet.bas.
    private async Task<(RenameWorkspace Workspace, Uri Fleet)> ComposeFleetAsync()
    {
        var (documents, parsing) = Services();
        var options = Microsoft.Extensions.Options.Options.Create(new SdkAppOptions
        {
            Workspace = new SdkWorkspaceOptions { WorkspaceUri = ConsoleRoot, Language = "vba" },
        });
        var rename = new RenameService(documents, parsing, Sut(documents, parsing), _libraries, options, NullLogger<RenameService>.Instance, _projects);
        return ((await rename.ComposeAsync(CancellationToken.None))!, _modules.Single(module => module.Document.Name == "Fleet").Document.Id.Uri.ToUri());
    }
}
