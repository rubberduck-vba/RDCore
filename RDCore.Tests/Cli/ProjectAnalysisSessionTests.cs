using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace;
using RDCore.Symbols;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdcore/host/project/analyze</c> and <c>/release</c>: a project of the workspace the host does not run is analyzed in a session of its own, which holds
/// its modules and no other project's, and whose models are asked for by the address of a module.
/// </summary>
[TestClass]
public sealed class ProjectAnalysisSessionTests
{
    private static readonly string App = Path.Combine(Path.GetTempPath(), "rdcore-analysis-ws", "App");
    private static readonly string Tools = Path.Combine(Path.GetTempPath(), "rdcore-analysis-ws", "Tools");

    // each project has a module named Common, and a module of its own; each Common declares a function the other's does not.
    private static readonly (string Root, string Name, string Source)[] Modules =
    [
        (App, "Common", "Attribute VB_Name = \"Common\"\r\nOption Explicit\r\nPublic Function FromApp() As Long\r\nFromApp = 1\r\nEnd Function\r\n"),
        (App, "AppOnly", "Attribute VB_Name = \"AppOnly\"\r\nOption Explicit\r\nPublic Sub Main()\r\nDebug.Print FromApp\r\nEnd Sub\r\n"),
        (Tools, "Common", "Attribute VB_Name = \"Common\"\r\nOption Explicit\r\nPublic Function FromTools() As Long\r\nFromTools = 2\r\nEnd Function\r\n"),
        (Tools, "ToolsOnly", "Attribute VB_Name = \"ToolsOnly\"\r\nOption Explicit\r\nPublic Sub Run()\r\nDebug.Print FromTools\r\nEnd Sub\r\n"),
    ];

    private readonly MockFileSystem _files = new();
    private readonly EnvironmentSessionProvider _runtime;
    private readonly ProjectAnalysisSessions _analyses;

    public ProjectAnalysisSessionTests()
    {
        foreach (var (root, name, source) in Modules)
        {
            _files.AddFile(Path.Combine(root, name + ".bas"), new MockFileData(source));
        }

        WriteProject(App, "App", "Common.bas", "AppOnly.bas");
        WriteProject(Tools, "Tools", "Common.bas", "ToolsOnly.bas");
        var profile = new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false);
        _runtime = new EnvironmentSessionProvider(profile, _files, NullLogger<EnvironmentSessionProvider>.Instance);
        _analyses = new ProjectAnalysisSessions(profile, _files, NullLogger<ProjectAnalysisSessions>.Instance);
    }

    private void WriteProject(string root, string name, params string[] modules)
        => _files.AddFile(Path.Combine(root, ProjectFile.FileName), new MockFileData(JsonSerializer.Serialize(new ProjectFile(root, new RDCoreProject
        {
            Name = name,
            Modules = [.. modules.Select(module => new RDCoreModule { RelativeUri = module })],
        }))));

    // the host as it initializes: the runtime session is composed of the project it runs.
    private async Task ComposeAppAsync()
    {
        var project = await TestProjectFileLoader.Of(_files).LoadAsync(App);
        _runtime.Compose(project.ProjectInfo, SymbolUri.Root(project.Uri));
    }

    private Task<HostProjectAnalyzeResult> AnalyzeAsync(string root)
        => new HostProjectAnalyzeHandler(_runtime, _analyses, TestProjectFileLoader.Of(_files), Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()),
            NullLogger<HostProjectAnalyzeHandler>.Instance).Handle(new HostProjectAnalyzeParams { WorkspaceRoot = SymbolUri.Root(root) }, CancellationToken.None);

    // what the language server does for a project: its modules are defined under its root, in the phases, their code loaded.
    private async Task DefineAsync(string root)
    {
        var workspaceRoot = SymbolUri.Root(root);
        var parsed = Modules.Where(module => module.Root == root).Select(module => (
            Uri: SymbolUri.Module(workspaceRoot, module.Name), module.Name,
            Parse: new ModuleParser().Parse(new Uri(Path.Combine(root, module.Name + ".bas")), module.Source))).ToList();
        var resolver = WorkspaceSymbolResolver.Compose(workspaceRoot, parsed.Select(module => (module.Uri, ModuleType.StdModule, module.Parse)), new IntrinsicSymbolResolver(), true);

        var define = new DefineSymbolsHandler(_runtime, _analyses, Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance);
        foreach (var codeOnly in new[] { false, true })
        {
            foreach (var module in parsed)
            {
                var symbols = new SyntaxTreeSymbolProvider(workspaceRoot, module.Uri, ModuleType.StdModule, module.Parse, resolver, withImplicitDeclarations: true).ProvideSymbols();
                await define.Handle(new DefineSymbolsParams
                {
                    WorkspaceRoot = workspaceRoot,
                    ModuleUri = module.Uri,
                    ModuleName = module.Name,
                    Symbols = codeOnly ? [] : SymbolDescriptorProjector.Project(symbols, module.Uri),
                    Directives = module.Parse.SyntaxTree.GetModuleDirectives(),
                    ParseResultJson = codeOnly ? PlatformJson.Serialize(module.Parse) : string.Empty,
                    CodeOnly = codeOnly,
                }, CancellationToken.None);
            }
        }
    }

    private async Task<string[]> ModelsAtAsync(string root, string module)
    {
        var result = await new HostSemanticsHandler(_runtime, _analyses).Handle(
            new HostSemanticsParams { ModuleName = module, ModuleUri = SymbolUri.Module(root, module) }, CancellationToken.None);
        return [.. PlatformJson.Deserialize<SemanticsPayload>(result.Json).Modules.Select(model => model.Module.AbsoluteUri)];
    }

    private static string[] MembersOf(SDK.Runtime.Abstract.Execution.IRuntimeSession session, string root, string module)
        => [.. session.Symbols.MembersOf(SymbolUri.Module(root, module)).Select(member => member.Name).Order(StringComparer.OrdinalIgnoreCase)];

    private Task<HostProjectAnalyzeResult> AnalyzeImplicitAsync(Uri root)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions());
        return new HostProjectAnalyzeHandler(_runtime, _analyses, TestProjectFileLoader.Of(_files), options, NullLogger<HostProjectAnalyzeHandler>.Instance)
            .Handle(new HostProjectAnalyzeParams { WorkspaceRoot = root, Implicit = true }, CancellationToken.None);
    }

    private static string[] ReferencesOf(SDK.Runtime.Abstract.Execution.IRuntimeSession session)
        => [.. session.References.Select(reference => reference.Name).Order(StringComparer.OrdinalIgnoreCase)];

    // the implicit project of a document no project lists has no folder to read: it has the name and the libraries of the project the host runs, as the
    // language server binds the document, and none of the workspace's projects.
    [TestMethod]
    public async Task AnImplicitProject_IsComposedOfNoFolder_WithTheLibrariesTheRunningProjectReferences()
    {
        await ComposeAppAsync();
        var root = SymbolUri.Root(Path.Combine(Path.GetTempPath(), "LoneFolder", "Lone.bas"));

        var analyzed = await AnalyzeImplicitAsync(root);

        Assert.IsTrue(analyzed.Composed);
        Assert.AreEqual(0, analyzed.ModuleCount, "it has no module until the language server defines the document in it");
        Assert.IsTrue(_analyses.TryGet(root, out var analysis));
        Assert.AreEqual(_runtime.Composed!.Project.Name, analysis.ProjectName, "the name of the running project, and not the folder's");
        CollectionAssert.AreEqual(ReferencesOf(_runtime.Session), ReferencesOf(analysis.Session));
    }

    // it is composed once the runtime session is, as any project is: before, the language server asks again at its next sync.
    [TestMethod]
    public async Task AnImplicitProject_IsNotComposedBeforeTheRuntimeSessionIs()
    {
        var root = SymbolUri.Root(Path.Combine(Path.GetTempPath(), "rdcore-implicit-early", "Lone.bas"));

        var analyzed = await AnalyzeImplicitAsync(root);

        Assert.IsFalse(analyzed.Composed);
        Assert.IsFalse(_analyses.TryGet(root, out _));
    }

    // the session is set a moment before what it was composed from is: a request that arrives between the two is answered as one before the session is.
    [TestMethod]
    public async Task AnImplicitProject_IsNotComposed_WhileWhatTheSessionWasComposedFromIsNotSetYet()
    {
        var provider = Substitute.For<IEnvironmentSessionProvider>();
        provider.IsComposed.Returns(true);
        provider.Composed.Returns((ComposedProject?)null);
        var root = SymbolUri.Root(Path.Combine(Path.GetTempPath(), "rdcore-implicit-between", "Lone.bas"));
        var options = Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions());
        var handler = new HostProjectAnalyzeHandler(
            provider, _analyses, TestProjectFileLoader.Of(_files), options, NullLogger<HostProjectAnalyzeHandler>.Instance);

        var analyzed = await handler.Handle(new HostProjectAnalyzeParams { WorkspaceRoot = root, Implicit = true }, CancellationToken.None);

        Assert.IsFalse(analyzed.Composed);
        Assert.IsFalse(_analyses.TryGet(root, out _));
    }

    [TestMethod]
    public async Task AnotherProject_IsAnalyzedInASessionOfItsOwn_AndItsModuleIsAskedForByItsAddress()
    {
        await ComposeAppAsync();
        await DefineAsync(App);

        var analyzed = await AnalyzeAsync(Tools);
        await DefineAsync(Tools);

        Assert.IsTrue(analyzed.Composed);
        Assert.AreEqual(2, analyzed.ModuleCount);
        CollectionAssert.AreEqual(new[] { SymbolUri.Module(Tools, "Common").AbsoluteUri }, await ModelsAtAsync(Tools, "Common"));
        CollectionAssert.AreEqual(new[] { SymbolUri.Module(App, "Common").AbsoluteUri }, await ModelsAtAsync(App, "Common"));
    }

    // an analysis session is never run: its file statements reach neither the machine's disk nor the file system its modules are read from, which is the
    // user's disk in the host.
    [TestMethod]
    public async Task AnAnalysisSession_ReadsAndWritesNoFileOfTheUsers()
    {
        await ComposeAppAsync();
        await AnalyzeAsync(Tools);
        Assert.IsTrue(_analyses.TryGet(SymbolUri.Root(Tools), out var analysis));
        var there = Path.Combine(Path.GetTempPath(), $"rdcore-analysis-there-{Guid.NewGuid():N}.txt");
        var written = Path.Combine(Path.GetTempPath(), $"rdcore-analysis-written-{Guid.NewGuid():N}.txt");
        var module = Path.Combine(Tools, "Common.bas");
        File.WriteAllBytes(there, [1, 2, 3]);
        try
        {
            Assert.IsNotNull(analysis.Session.Files.TryReadAll(there, out _), "a file on the machine's disk is not the session's to read");
            Assert.IsNotNull(analysis.Session.Files.TryReadAll(module, out _), "nor a file of the modules' file system");

            _ = analysis.Session.Files.TryWriteAll(written, [4]);
            _ = analysis.Session.Files.TryWriteAll(module, [4]);

            Assert.IsFalse(File.Exists(written), "the machine's disk is not written");
            Assert.AreEqual(Modules.Single(each => each.Root == Tools && each.Name == "Common").Source, _files.File.ReadAllText(module),
                "nor the modules' file system");
        }
        finally
        {
            File.Delete(there);
            File.Delete(written);
        }
    }

    [TestMethod]
    public async Task AProject_IsANamespaceOfItsOwn_EachWay()
    {
        await ComposeAppAsync();
        await DefineAsync(App);
        await AnalyzeAsync(Tools);
        await DefineAsync(Tools);
        Assert.IsTrue(_analyses.TryGet(SymbolUri.Root(Tools), out var tools));

        // the runtime session has the modules of the project it runs, and none of the other's.
        Assert.IsTrue(_runtime.Session.Symbols.TryGetModule("AppOnly", out _));
        Assert.IsFalse(_runtime.Session.Symbols.TryGetModule("ToolsOnly", out _));
        CollectionAssert.AreEqual(new[] { "FromApp" }, MembersOf(_runtime.Session, App, "Common"));

        // and the analysis session the other way around: its Common is its own.
        Assert.IsTrue(tools.Session.Symbols.TryGetModule("ToolsOnly", out _));
        Assert.IsFalse(tools.Session.Symbols.TryGetModule("AppOnly", out _));
        CollectionAssert.AreEqual(new[] { "FromTools" }, MembersOf(tools.Session, Tools, "Common"));
    }

    [TestMethod]
    public async Task TheProjectTheHostRuns_IsNotAnalyzedApart()
    {
        await ComposeAppAsync();

        var analyzed = await AnalyzeAsync(App);

        Assert.IsFalse(analyzed.Composed);
        Assert.IsEmpty(_analyses.All);
    }

    [TestMethod]
    public async Task NothingIsAnalyzed_BeforeTheRuntimeSessionIsComposed()
    {
        var analyzed = await AnalyzeAsync(Tools);

        Assert.IsFalse(analyzed.Composed);
        Assert.IsEmpty(_analyses.All);
    }

    [TestMethod]
    public async Task AReleasedProject_HasNoModel_AndReleasingItAgainIsNoError()
    {
        await ComposeAppAsync();
        await AnalyzeAsync(Tools);
        await DefineAsync(Tools);
        var release = new HostProjectReleaseHandler(_analyses, NullLogger<HostProjectReleaseHandler>.Instance);

        var first = await release.Handle(new HostProjectReleaseParams { WorkspaceRoot = SymbolUri.Root(Tools) }, CancellationToken.None);
        var again = await release.Handle(new HostProjectReleaseParams { WorkspaceRoot = SymbolUri.Root(Tools) }, CancellationToken.None);

        Assert.IsTrue(first.Released);
        Assert.IsFalse(again.Released);
        Assert.IsEmpty(await ModelsAtAsync(Tools, "Common"));
    }

    [TestMethod]
    public async Task AModuleOfAProjectThatIsNotAnalyzed_HasNoModel_WhateverTheRuntimeSessionHasOfItsName()
    {
        await ComposeAppAsync();
        await DefineAsync(App);

        Assert.IsEmpty(await ModelsAtAsync(Tools, "Common"));
    }

    [TestMethod]
    public async Task DiscardingByTheAddressOfAnAnalyzedModule_ChangesNeitherSession()
    {
        await ComposeAppAsync();
        await DefineAsync(App);
        await AnalyzeAsync(Tools);
        await DefineAsync(Tools);
        Assert.IsTrue(_analyses.TryGet(SymbolUri.Root(Tools), out var tools));

        await DiscardAsync(root: null, Tools, "Common");

        CollectionAssert.AreEqual(new[] { "FromApp" }, MembersOf(_runtime.Session, App, "Common"));
        CollectionAssert.AreEqual(new[] { "FromTools" }, MembersOf(tools.Session, Tools, "Common"));
    }

    // a discard that names the root of an analyzed project takes the module out of that project's session, and of no other: the runtime session's module
    // of that name, and the project's other modules, stay.
    [TestMethod]
    public async Task DiscardingWithTheRootOfAnAnalyzedProject_TakesTheModuleOutOfItsSessionOnly()
    {
        await ComposeAppAsync();
        await DefineAsync(App);
        await AnalyzeAsync(Tools);
        await DefineAsync(Tools);
        Assert.IsTrue(_analyses.TryGet(SymbolUri.Root(Tools), out var tools));

        var discarded = await DiscardAsync(root: Tools, Tools, "Common");

        Assert.IsGreaterThan(0, discarded.Discarded);
        Assert.IsEmpty(MembersOf(tools.Session, Tools, "Common"));
        CollectionAssert.AreEqual(new[] { "Run" }, MembersOf(tools.Session, Tools, "ToolsOnly"));
        CollectionAssert.AreEqual(new[] { "FromApp" }, MembersOf(_runtime.Session, App, "Common"));
    }

    // the root of the project the host runs is no analyzed project's: a discard that names it is the runtime session's, as one that names none.
    [TestMethod]
    public async Task DiscardingWithTheRootOfTheProjectTheHostRuns_TakesTheModuleOutOfTheRuntimeSession()
    {
        await ComposeAppAsync();
        await DefineAsync(App);
        await AnalyzeAsync(Tools);
        await DefineAsync(Tools);
        Assert.IsTrue(_analyses.TryGet(SymbolUri.Root(Tools), out var tools));

        await DiscardAsync(root: App, App, "Common");

        Assert.IsEmpty(MembersOf(_runtime.Session, App, "Common"));
        CollectionAssert.AreEqual(new[] { "FromTools" }, MembersOf(tools.Session, Tools, "Common"));
    }

    private Task<DiscardResult> DiscardAsync(string? root, string projectOf, string module)
        => new HostDiscardHandler(_runtime, _analyses, NullLogger<HostDiscardHandler>.Instance, ModuleWorkspace.NoRuns(_runtime)).Handle(new HostDiscardParams
        {
            WorkspaceRoot = root is null ? null : SymbolUri.Root(root),
            ModuleUri = SymbolUri.Module(projectOf, module),
            ModuleName = module,
        }, CancellationToken.None);
}
