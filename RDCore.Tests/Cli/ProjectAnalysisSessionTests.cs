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

    // what the language server does for a document of no project: each of its modules is the session's own (DefineSymbolsParams.SessionModule), defined under
    // the root it is sent with, of the kind it is sent as, and then its code loaded. The shell's program is sent so too, under the root of the project it runs.
    private async Task<DefineSymbolsResult> DefineSessionModuleAsync(
        Uri root, string name, string source, ModuleType kind = ModuleType.StdModule, bool replace = false)
    {
        var moduleUri = SymbolUri.Module(root, name);
        var parse = new ModuleParser().Parse(root, source);
        var resolver = WorkspaceSymbolResolver.Compose(root, [(moduleUri, kind, parse)], new IntrinsicSymbolResolver(), true);
        var symbols = new SyntaxTreeSymbolProvider(root, moduleUri, kind, parse, resolver, withImplicitDeclarations: true).ProvideSymbols();
        var define = new DefineSymbolsHandler(_runtime, _analyses, Substitute.For<IErrorDetailsRecorder>(), NullLogger<DefineSymbolsHandler>.Instance);
        var request = new DefineSymbolsParams { WorkspaceRoot = root, ModuleUri = moduleUri, ModuleName = name, ModuleType = kind, SessionModule = true, Replace = replace };
        _ = await define.Handle(request with { Symbols = SymbolDescriptorProjector.Project(symbols, moduleUri) }, CancellationToken.None);
        return await define.Handle(request with { ParseResultJson = PlatformJson.Serialize(parse), CodeOnly = true }, CancellationToken.None);
    }

    private static string[] MembersAt(SDK.Runtime.Abstract.Execution.IRuntimeSession session, Uri root, string module)
        => [.. session.Symbols.MembersOf(SymbolUri.Module(root, module)).Select(member => member.Name).Order(StringComparer.OrdinalIgnoreCase)];

    private static Uri LoneFile(string folder, string file) => SymbolUri.Root(Path.Combine(Path.GetTempPath(), "rdcore-lone-ws", folder, file));

    // the implicit project lists no module: the document's module, which the language server sends as the session's own, is a module of the kind it is sent
    // as, whose code is loaded and analyzed as a project's is.
    [TestMethod]
    [DataRow(ModuleType.StdModule, DisplayName = "a standard module")]
    [DataRow(ModuleType.ClassModule, DisplayName = "a class module")]
    public async Task TheModuleOfADocumentOfNoProject_IsAModuleOfItsImplicitProject_WhoseCodeIsLoaded(ModuleType kind)
    {
        await ComposeAppAsync();
        var root = LoneFile("Folder", kind == ModuleType.StdModule ? "Lone.bas" : "Lone.cls");
        Assert.IsTrue((await AnalyzeImplicitAsync(root)).Composed);

        var loaded = await DefineSessionModuleAsync(root, "Lone", "Public Sub Main()\r\n    Dim n As Long\r\n    n = 1 / 0\r\nEnd Sub\r\n", kind);

        Assert.IsTrue(_analyses.TryGet(root, out var analysis));
        Assert.IsTrue(analysis.Session.Symbols.TryGetModule("Lone", out var module), "the document's module is the implicit project's");
        Assert.AreEqual(kind == ModuleType.ClassModule, module is VBClassModuleSymbol, "of the kind it was sent as");
        Assert.IsEmpty(loaded.CodeErrors, string.Join("; ", loaded.CodeErrors));
        var moduleUri = SymbolUri.Module(root, "Lone");
        var semantics = await new HostSemanticsHandler(_runtime, _analyses).Handle(
            new HostSemanticsParams { ModuleName = "Lone", ModuleUri = moduleUri }, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { moduleUri.AbsoluteUri },
            PlatformJson.Deserialize<SemanticsPayload>(semantics.Json).Modules.Select(model => model.Module.AbsoluteUri).ToArray(), "its code is analyzed");
        Assert.IsFalse(_runtime.Session.Symbols.TryGetModule("Lone", out _), "and it is no module of the project the host runs");
    }

    // the text of the document is all its module declares, unlike a line typed at a shell's prompt: what an edit deleted is gone.
    [TestMethod]
    public async Task ADocumentOfNoProject_DefinedAgain_DeclaresWhatItsTextSays()
    {
        await ComposeAppAsync();
        var root = LoneFile("Folder", "Lone.bas");
        Assert.IsTrue((await AnalyzeImplicitAsync(root)).Composed);
        Assert.IsTrue(_analyses.TryGet(root, out var analysis));
        _ = await DefineSessionModuleAsync(root, "Lone", "Public Sub Gone()\r\nEnd Sub\r\nPublic Sub Main()\r\nGone\r\nEnd Sub\r\n");
        CollectionAssert.AreEqual(new[] { "Gone", "Main" }, MembersAt(analysis.Session, root, "Lone"));

        var loaded = await DefineSessionModuleAsync(root, "Lone", "Public Sub Main()\r\nGone\r\nEnd Sub\r\n", replace: true);

        CollectionAssert.AreEqual(new[] { "Main" }, MembersAt(analysis.Session, root, "Lone"));
        Assert.IsNotEmpty(loaded.CodeErrors, "its call of the deleted Sub is reported");
    }

    // each document of no project is a project of its own: two of one module name (two Module1 files of two folders, an untitled buffer named as a module
    // of the project the host runs) each load, with their own members, and neither sees the other's, nor the running project's of its name.
    // One let go of takes its module out of the host, and leaves the other as it was.
    [TestMethod]
    public async Task DocumentsOfNoProject_OfOneModuleName_AreEachAProjectOfItsOwn_AndNoneSeesAnothers()
    {
        await ComposeAppAsync();
        await DefineAsync(App);
        var (first, second, untitled) = (LoneFile("First", "Module1.bas"), LoneFile("Second", "Module1.bas"), new Uri("untitled:Untitled-1"));
        foreach (var root in new[] { first, second, untitled })
        {
            Assert.IsTrue((await AnalyzeImplicitAsync(root)).Composed);
        }

        var loaded = new[]
        {
            await DefineSessionModuleAsync(first, "Module1", "Attribute VB_Name = \"Module1\"\r\nPublic Sub FromFirst()\r\nEnd Sub\r\n"),
            await DefineSessionModuleAsync(second, "Module1", "Attribute VB_Name = \"Module1\"\r\nPublic Sub FromSecond()\r\n    FromFirst\r\nEnd Sub\r\n"),
            await DefineSessionModuleAsync(untitled, "AppOnly", "Public Sub FromUntitled()\r\nEnd Sub\r\n"),
        };

        Assert.IsTrue(_analyses.TryGet(first, out var ofFirst));
        Assert.IsTrue(_analyses.TryGet(second, out var ofSecond));
        Assert.IsTrue(_analyses.TryGet(untitled, out var ofUntitled));
        Assert.IsTrue(ofFirst.Session.Symbols.TryGetModule("Module1", out _) && ofSecond.Session.Symbols.TryGetModule("Module1", out _),
            "each Module1 is a module of its own project");
        Assert.IsTrue(ofUntitled.Session.Symbols.TryGetModule("AppOnly", out _));
        Assert.IsEmpty(loaded[0].CodeErrors.Concat(loaded[2].CodeErrors), string.Join("; ", loaded.SelectMany(each => each.CodeErrors)));
        CollectionAssert.AreEqual(new[] { "FromFirst" }, MembersAt(ofFirst.Session, first, "Module1"));
        CollectionAssert.AreEqual(new[] { "FromSecond" }, MembersAt(ofSecond.Session, second, "Module1"));
        CollectionAssert.AreEqual(new[] { "FromUntitled" }, MembersAt(ofUntitled.Session, untitled, "AppOnly"));
        Assert.IsEmpty(MembersAt(ofSecond.Session, first, "Module1"), "the second has no module of the first: its call of FromFirst is bound to nothing");
        Assert.IsEmpty(MembersAt(ofFirst.Session, second, "Module1"));
        CollectionAssert.AreEqual(new[] { "Main" }, MembersOf(_runtime.Session, App, "AppOnly"), "the running project's AppOnly is its own");

        Assert.IsTrue(_analyses.Release(first));
        Assert.IsFalse(_analyses.TryGet(first, out _), "the first's module is out of the host");
        CollectionAssert.AreEqual(new[] { "FromSecond" }, MembersAt(ofSecond.Session, second, "Module1"), "the second's is as it was");
    }

    // the shell's program is the runtime session's own module, and a document of no project of the same name is its implicit project's: each is a module of
    // its own session, with its own members.
    [TestMethod]
    public async Task TheShellsProgram_AndADocumentOfNoProjectOfItsName_AreEachAModuleOfTheirOwnSession()
    {
        await ComposeAppAsync();
        var lone = LoneFile("Folder", "Program.bas");
        Assert.IsTrue((await AnalyzeImplicitAsync(lone)).Composed);

        var shell = await DefineSessionModuleAsync(SymbolUri.Root(App), "Program", "Public Sub FromShell()\r\nEnd Sub\r\n");
        var document = await DefineSessionModuleAsync(lone, "Program", "Public Sub FromDocument()\r\nEnd Sub\r\n");

        Assert.IsEmpty(shell.CodeErrors.Concat(document.CodeErrors), string.Join("; ", shell.CodeErrors.Concat(document.CodeErrors)));
        Assert.IsTrue(_analyses.TryGet(lone, out var analysis));
        Assert.IsTrue(_runtime.Session.Symbols.TryGetModule(SymbolUri.Module(SymbolUri.Root(App), "Program"), out _));
        Assert.IsTrue(analysis.Session.Symbols.TryGetModule(SymbolUri.Module(lone, "Program"), out _));
        CollectionAssert.AreEqual(new[] { "FromShell" }, MembersOf(_runtime.Session, App, "Program"));
        CollectionAssert.AreEqual(new[] { "FromDocument" }, MembersAt(analysis.Session, lone, "Program"));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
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
    [TestCategory(TestCategories.Slow)]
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
