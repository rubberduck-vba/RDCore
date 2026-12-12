using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.External;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.Runtime.Composer;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Composer;

/// <summary>
/// A workspace composed in process (<see cref="WorkspaceProgramLoader.ComposeWorkspace"/>), checked against the names the language server binds
/// (<see cref="IReferencedProjectService.Compose"/>): the same symbols, each of the same kind and declared type, for a project that references a project
/// of the workspace and has a module whose block a <c>#If</c> splits (MS-VBAL §3.4). <c>rdc port</c> and <c>rdc build</c> bind from the first, an editor
/// from the second.
/// </summary>
[TestClass]
public sealed class ComposeWorkspaceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-compose-workspace");

    private static readonly string Greetings = ModuleWorkspace.StandardModule("Greetings", "Option Explicit",
        "Public Function Greeting(ByVal Name As String) As String", "    Greeting = \"ahoy \" & Name", "End Function");

    private static readonly string GridCoord = ModuleWorkspace.ClassModule("GridCoord",
        "Attribute VB_Creatable = True", "Attribute VB_Exposed = True", "Option Explicit",
        "Public X As Long", "Public Function Moved(ByVal By As Long) As Long", "    Moved = X + By", "End Function");

    private static readonly string Program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()",
        "    Dim c As GridCoord", "    Set c = New GridCoord", "    Debug.Print Greeting(\"crew\") & c.Moved(3)", "End Sub");

    // NavalLib references NavalCharts, whose class Ship is the type of what NavalLib's Fleet returns: the project references a chain of projects.
    private static readonly string Ship = ModuleWorkspace.ClassModule("Ship",
        "Attribute VB_Creatable = True", "Attribute VB_Exposed = True", "Option Explicit", "Public Name As String");

    private static readonly string Fleet = ModuleWorkspace.StandardModule("Fleet", "Option Explicit",
        "Public Function Flagship() As Ship", "    Set Flagship = New Ship", "End Function");

    // the block of Twice starts in one branch of the #If and ends outside it: only the live branch's lines are the block's.
    private static readonly string Split = ModuleWorkspace.StandardModule("Split",
        "Public Counter As GridCoord", "#If VBA7 Then", "Public Function Twice(ByVal N As Long) As Long", "#Else",
        "Public Function Twice(ByVal N As Integer) As Integer", "#End If", "    Twice = N * 2", "End Function");

    // the workspace as the loader composes it, and the symbols the language server composes for the same workspace.
    private static async Task<(ComposedWorkspace Composed, IReadOnlyList<Symbol> Language)> BothAsync()
    {
        var fileSystem = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib", "NavalCharts"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program), ("Split.bas", Split)]),
            ("NavalLib", "NavalLib", ["NavalCharts"], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord), ("Fleet.bas", Fleet)]),
            ("NavalCharts", "NavalCharts", [], [("Ship.cls", Ship)]));
        var source = new DirectoryLibrarySource(fileSystem, string.Empty);
        var options = Options.Create(new SdkAppOptions());
        var workspace = await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), Path.Combine(Root, "NavalConsole"));
        var profile = WorkspaceProgramLoader.InTheLanguageOf(workspace, RuntimeEnvironmentProfile.Default);
        var loader = new WorkspaceProgramLoader(fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance, source, options);
        using var provider = new EnvironmentSessionProvider(
            profile, fileSystem, NullLogger<EnvironmentSessionProvider>.Instance, source, ExternalWorld.None, options: options);
        provider.Compose(workspace.Project, workspace.RootUri,
            [.. workspace.ReferencedAtAnyDepth.Select(each => new RDCore.Runtime.Support.Host.ReferencedProject(each.Name, each.Workspace.Project))]);

        var problems = new List<string>();
        var composed = loader.ComposeWorkspace(provider, workspace, workspace.RootUri, problems, documents: null);
        Assert.IsEmpty(problems, string.Join("; ", problems));
        var language = LanguageServerSymbols(workspace, composed, source, provider);
        return (composed, language);
    }

    // what ReferencedProjectService.Compose gives for the project: the modules its documents are parsed as, each parsed as the module is, the libraries as the
    // language server's library service gives them for the language of the session.
    private static IReadOnlyList<Symbol> LanguageServerSymbols(
        ProgramWorkspace workspace, ComposedWorkspace composed, ILibrarySource source, EnvironmentSessionProvider provider)
    {
        var language = provider.Session.Environment.Language;
        var is64Bit = provider.Session.Environment.Is64Bit;
        IReadOnlyList<ProgramWorkspace> every = [workspace, .. Referenced(workspace)];
        var projects = every.Select(each => new WorkspaceProject(each.RootUri.LocalPath, new ProjectFile(each.RootUri.LocalPath, each.Project))).ToList();
        var parsed = new List<(WorkspaceDocument Document, ModuleParseResult Parse)>();
        foreach (var each in every)
        {
            var folder = each.RootUri.LocalPath;
            foreach (var module in each.Modules)
            {
                var document = new WorkspaceDocument(module.RelativePath, folder, module.Source) { Projects = [folder] };
                var parse = new ModuleParser().Parse(document.Id.Uri.ToUri(), module.Source);
                parsed.Add((document, composed.Define.Chosen(parse, module.Source, text => new ModuleParser().Parse(document.Id.Uri.ToUri(), text))));
            }
        }

        var libraries = Substitute.For<IReferencedLibraryService>();
        ReferencedLibraries LoadOf(RDCoreProject project) => LibrarySymbolProvider.Load(source, project, language);
        libraries.Libraries.Returns(LoadOf(workspace.Project));
        libraries.LibrariesOf(default!).ReturnsForAnyArgs(call => LoadOf((RDCoreProject)call[0]));
        libraries.SymbolsUnder(default!).ReturnsForAnyArgs(
            call => [.. new LibrarySymbolProvider((Uri)call[0], LoadOf(workspace.Project), is64Bit).ProvideSymbols()]);
        libraries.SymbolsOf(default!, default!).ReturnsForAnyArgs(
            call => [.. new LibrarySymbolProvider((Uri)call[0], LoadOf((RDCoreProject)call[1]), is64Bit).ProvideSymbols()]);

        var workspaceProjects = Substitute.For<IWorkspaceProjects>();
        workspaceProjects.Projects.Returns(projects);
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(workspace.RootUri.LocalPath);
        documents.GetAllDocuments().Returns(_ => parsed.Select(each => each.Document).ToList());
        var parsing = Substitute.For<IParsingClientService>();
        parsing.TryGetCached(Arg.Any<Uri>(), out Arg.Any<ModuleParseResult>()).Returns(call =>
        {
            var parse = parsed.FirstOrDefault(each => each.Document.Id.Uri.ToUri().AbsoluteUri == ((Uri)call[0]).AbsoluteUri).Parse;
            call[1] = parse;
            return parse is not null;
        });

        var service = new ReferencedProjectService(
            libraries, workspaceProjects, documents, parsing, new IntrinsicSymbolResolver(is64Bit), Options.Create(new SdkAppOptions()));
        var root = SymbolUri.Root(workspace.RootUri.LocalPath);
        var (_, modules) = ProjectModules.Collect(documents, parsing, workspace.RootUri.LocalPath, root, default);
        return service.Compose(root, workspace.RootUri.LocalPath, modules).Symbols ?? [];
    }

    // the projects a workspace references, and those they reference in turn.
    private static IEnumerable<ProgramWorkspace> Referenced(ProgramWorkspace workspace)
        => workspace.ReferencedProjects.SelectMany(referenced => new[] { referenced.Workspace }.Concat(Referenced(referenced.Workspace)));

    // a symbol by its address and name, its kind, and the type it is declared as.
    private static string Describe(Symbol symbol)
        => $"{symbol.Uri.AbsoluteUri}|{symbol.Name}|{symbol.Kind}|{(symbol as ITypedSymbol)?.ResolvedType}";

    // the loader gives a referenced project's names from the project's composition (ReferencedProjectSymbols.ReferencesOf), as the language server does: a
    // type of the referenced project, GridCoord here, is bound.
    [TestMethod]
    public async Task TheSymbolsOfTheLoadersComposition_AreTheLanguageServers_SymbolForSymbol()
    {
        var (composed, language) = await BothAsync();

        var loader = composed.Composition.Symbols!.Select(Describe).Order(StringComparer.Ordinal).ToArray();
        var server = language.Select(Describe).Order(StringComparer.Ordinal).ToArray();

        Assert.IsNotEmpty(loader);
        Assert.IsTrue(loader.Any(each => each.Contains("|Twice|", StringComparison.Ordinal)), "the block the #If splits is a symbol");
        var differences = string.Join(Environment.NewLine, loader.Except(server).Select(each => $"loader only: {each}")
            .Concat(server.Except(loader).Select(each => $"server only: {each}")));
        Assert.AreEqual(server.Length, loader.Length, $"loader {loader.Length}, language server {server.Length}{Environment.NewLine}{differences}");
        CollectionAssert.AreEqual(server, loader, differences);

        var counter = composed.Composition.Symbols!.OfType<ITypedSymbol>().Single(symbol => ((Symbol)symbol).Name == "Counter");
        Assert.AreEqual("GridCoord", counter.ResolvedType.Name, "a type of the referenced project is bound");

        var flagship = composed.Composition.Symbols!.OfType<ITypedSymbol>().Single(symbol => ((Symbol)symbol).Name == "Flagship");
        Assert.AreEqual("Ship", flagship.ResolvedType.Name, "a type of the project the referenced project references is bound");
    }

    [TestMethod]
    public async Task TheComposition_HasTheModulesOfTheProject_AndTheProjectsItReferences()
    {
        var (composed, _) = await BothAsync();

        CollectionAssert.AreEquivalent(new[] { "Program", "Split" }, composed.Own.Select(module => module.Name).ToArray());
        // the project it references and the project that one references: the session defines each, once.
        CollectionAssert.AreEquivalent(new[] { "NavalLib", "NavalCharts" }, composed.Projects.Select(project => project.Name).ToArray());
        var lib = composed.Projects.Single(project => project.Name == "NavalLib");
        CollectionAssert.AreEquivalent(new[] { "Fleet", "Greetings", "GridCoord" }, lib.Modules.Select(module => module.Name).ToArray());
        var charts = composed.Projects.Single(project => project.Name == "NavalCharts");
        CollectionAssert.AreEquivalent(new[] { "Ship" }, charts.Modules.Select(module => module.Name).ToArray());
    }
}
