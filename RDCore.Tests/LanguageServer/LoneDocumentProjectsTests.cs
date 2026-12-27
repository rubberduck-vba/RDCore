using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A document that is a module of no project (one the client holds open that no project lists, a file or not) is a project of its own, which the host
/// analyzes in a session of its own (<c>HostProjectAnalyzeParams.Implicit</c>): the language server composes it when it synchronizes the document, from the
/// one enumeration of the open ones that the workspace's sync lets go of the others by, and no module of the workspace is defined by it or binds its names.
/// </summary>
[TestClass]
public sealed class LoneDocumentProjectsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-lone-ws");
    private static readonly string Elsewhere = Path.Combine(Path.GetTempPath(), "rdcore-lone-elsewhere");

    private static readonly Uri Inside = new(Path.Combine(Root, "Module1.bas"));
    private static readonly Uri OneFile = new(Path.Combine(Elsewhere, "Alpha.bas"));
    private static readonly Uri OtherFile = new(Path.Combine(Elsewhere, "Beta.bas"));
    private static readonly Uri Untitled = new("untitled:Untitled-1");

    private const string Text = "Public Sub Foo()\r\nEnd Sub";

    private readonly MockFileSystem _files = new();
    private readonly DocumentStateProvider _state = new(NullLogger<DocumentStateProvider>.Instance);
    private readonly WorkspaceDocumentService _documents;
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IRDCoreClientApp _host = Substitute.For<IRDCoreClientApp>();
    private readonly IWorkspaceProjects _projects = OneProject.Registry();
    private readonly List<DefineSymbolsParams> _defined = [];
    private readonly List<HostDiscardParams> _discarded = [];
    private readonly List<HostProjectAnalyzeParams> _analyzed = [];
    private readonly List<HostProjectReleaseParams> _released = [];
    private readonly SymbolSyncService _sync;
    private readonly WorkspaceCompositionCache _compositions = new();

    public LoneDocumentProjectsTests()
    {
        _documents = new WorkspaceDocumentService(_state, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        _documents.Initialize(Root);

        // the parse of each document is of the text it has now.
        _parsing.TryGetCached(Arg.Any<Uri>(), out Arg.Any<ModuleParseResult>()).Returns(call => Parsed((Uri)call[0], call, 1));
        _parsing.TryGetCached(Arg.Any<Uri>(), Arg.Any<int>(), out Arg.Any<ModuleParseResult>()).Returns(call => Parsed((Uri)call[0], call, 2));

        _host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(DefineSymbols), nameof(SessionDiscard), nameof(ProjectAnalysis)] });
        _host.SendRequestAsync<DefineSymbolsParams, DefineSymbolsResult>(Arg.Any<DefineSymbolsParams>(), Arg.Any<CancellationToken>())
            .Returns(call => { _defined.Add(call.Arg<DefineSymbolsParams>()); return Task.FromResult(new DefineSymbolsResult { Defined = 1 }); });
        _host.SendRequestAsync<HostDiscardParams, DiscardResult>(Arg.Any<HostDiscardParams>(), Arg.Any<CancellationToken>())
            .Returns(call => { _discarded.Add(call.Arg<HostDiscardParams>()); return Task.FromResult(new DiscardResult()); });
        _host.SendRequestAsync<HostProjectAnalyzeParams, HostProjectAnalyzeResult>(Arg.Any<HostProjectAnalyzeParams>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _analyzed.Add(call.Arg<HostProjectAnalyzeParams>());
                return Task.FromResult(new HostProjectAnalyzeResult { Composed = true });
            });
        _host.SendRequestAsync<HostProjectReleaseParams, HostProjectReleaseResult>(Arg.Any<HostProjectReleaseParams>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _released.Add(call.Arg<HostProjectReleaseParams>());
                return Task.FromResult(new HostProjectReleaseResult { Released = true });
            });
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);

        var options = Options.Create(new SdkAppOptions());
        var composer = OneProject.Composer(_documents, _parsing, new NoLibraries(), options, _projects);
        _sync = new SymbolSyncService(orchestration, _parsing, _documents, new IntrinsicSymbolResolver(), options,
            NullLogger<SymbolSyncService>.Instance, _projects, composer, compositions: _compositions);
    }

    private bool Parsed(Uri uri, NSubstitute.Core.CallInfo call, int outIndex)
    {
        if (!_documents.TryGetDocument(uri, out var document))
        {
            return false;
        }

        call[outIndex] = new ModuleParser().Parse(uri, document.Text);
        return true;
    }

    private async Task TheWorkspaceListsItsModule()
    {
        _files.AddFile(Inside.LocalPath, new MockFileData(Text));
        var id = new TextDocumentIdentifier(Inside);
        _state.Initialize([id]);
        Assert.IsTrue(await _documents.TryLoadAsync(id));
    }

    private WorkspaceDocument Opened(Uri address, string text = Text)
        => _documents.Open(address, text, 1);

    private Uri RootOfLone(Uri address) => _documents.TryGetDocument(address, out var document) ? document.ProjectRoot : throw new InvalidOperationException();

    private IEnumerable<string> DefinedUnder(Uri root)
        => _defined.Where(each => each.WorkspaceRoot is { } under && SymbolUri.SameRoot(under, root))
            .Select(each => each.ModuleName).Distinct(StringComparer.OrdinalIgnoreCase);

    private static bool Same(Uri? left, Uri right) => left is not null && SymbolUri.SameRoot(left, right);

    [TestMethod]
    public async Task ADocumentNoProjectLists_IsComposedThroughTheCache()
    {
        _documents.Initialize(string.Empty);
        Opened(OneFile);

        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);

        Assert.AreEqual(1, _compositions.Composed);
    }

    [TestMethod]
    public async Task ADocumentNoProjectLists_HoldsOneComposition_HoweverOftenItIsSynced()
    {
        _documents.Initialize(string.Empty);
        Opened(OneFile);

        for (var sync = 0; sync < 3; sync++)
        {
            // each sync is of another parse (Parsed), as it is after an edit.
            await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);
        }

        Assert.AreEqual(3, _compositions.Composed);
        Assert.AreEqual(1, _compositions.Held);
    }

    // each path of a document of no project: a file in a folder-less server, an untitled buffer, a file outside the workspace's folders.
    [TestMethod]
    public async Task AFileNoProjectLists_NoFolderGiven_IsAProjectOfItsOwn_AndTheHostIsToldAnImplicitProject()
    {
        _documents.Initialize(string.Empty);
        var document = Opened(OneFile);

        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);

        Assert.IsTrue(document.IsLone);
        var told = _analyzed.Single();
        Assert.IsTrue(told.Implicit);
        Assert.IsTrue(Same(told.WorkspaceRoot, document.ProjectRoot), "under the document's own address");
        CollectionAssert.AreEqual(new[] { "Alpha" }, DefinedUnder(document.ProjectRoot).ToArray());
    }

    [TestMethod]
    public async Task AnUntitledBuffer_IsAProjectOfItsOwn_AndTheHostIsToldAnImplicitProject()
    {
        var document = Opened(Untitled);

        await _sync.SyncDocumentAsync(Untitled, CancellationToken.None);

        Assert.IsTrue(document.IsLone);
        Assert.IsTrue(_analyzed.Single().Implicit);
        Assert.AreEqual(1, DefinedUnder(document.ProjectRoot).Count());
    }

    [TestMethod]
    public async Task AFileOutsideTheWorkspacesFolders_IsAProjectOfItsOwn_AndTheHostIsToldAnImplicitProject()
    {
        await TheWorkspaceListsItsModule();
        var document = Opened(OneFile);

        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);

        Assert.IsTrue(document.IsLone);
        Assert.IsTrue(_analyzed.Single().Implicit);
        CollectionAssert.AreEqual(new[] { "Alpha" }, DefinedUnder(document.ProjectRoot).ToArray());
    }

    // N3: with no folder to be a module of, a document of no project is a module of the project of none.
    [TestMethod]
    public void OnAnEmptyRoot_ADocumentOfNoProject_IsNotCollectedIntoTheRuntimeProject()
    {
        _documents.Initialize(string.Empty);
        Opened(OneFile);
        Opened(Untitled);

        Assert.AreEqual(0, _documents.GetProjectDocuments(string.Empty).Count());
        var (_, modules) = ProjectModules.Collect(_documents, _parsing, string.Empty, null, CancellationToken.None);
        Assert.AreEqual(0, modules.Count);
    }

    // N2: the sync of the workspace and the sync of a document name the same open documents: one that is untitled is neither left out nor let go of.
    [TestMethod]
    public async Task AnUntitledBuffer_KeepsItsProject_WhenAnotherDocumentOfNoProjectCloses()
    {
        var untitled = Opened(Untitled);
        var file = Opened(OneFile);
        await _sync.SyncDocumentAsync(Untitled, CancellationToken.None);
        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);
        Assert.AreEqual(2, _analyzed.Count);

        await _documents.CloseAsync(OneFile);
        await _sync.SyncWorkspaceAsync(CancellationToken.None);

        Assert.AreEqual(1, _released.Count);
        Assert.IsTrue(Same(_released[0].WorkspaceRoot, file.ProjectRoot), "the closed one's project is let go of");
        Assert.AreEqual(2, _analyzed.Count, "the untitled buffer's is not composed again, nor released");
        Assert.IsFalse(Same(_released[0].WorkspaceRoot, untitled.ProjectRoot));
    }

    [TestMethod]
    public async Task TheWorkspacesSync_ComposesTheProjectOfEachOpenDocumentOfNoProject_AFileOrNot()
    {
        var untitled = Opened(Untitled);
        var file = Opened(OneFile);

        await _sync.SyncWorkspaceAsync(CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { untitled.ProjectRoot.AbsoluteUri, file.ProjectRoot.AbsoluteUri },
            _analyzed.Select(each => each.WorkspaceRoot.AbsoluteUri).ToArray());
    }

    [TestMethod]
    public async Task TwoDocumentsOfNoProject_AreTwoProjects_AndEachDefinesOnlyItsOwnModule()
    {
        var alpha = Opened(OneFile);
        var beta = Opened(OtherFile);

        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);
        await _sync.SyncDocumentAsync(OtherFile, CancellationToken.None);

        Assert.IsFalse(Same(alpha.ProjectRoot, beta.ProjectRoot));
        CollectionAssert.AreEqual(new[] { "Alpha" }, DefinedUnder(alpha.ProjectRoot).ToArray());
        CollectionAssert.AreEqual(new[] { "Beta" }, DefinedUnder(beta.ProjectRoot).ToArray());
    }

    [TestMethod]
    public async Task AModuleOfTheWorkspace_IsDefinedUnderTheWorkspacesRoot_WhateverIsOpenOfNoProject()
    {
        await TheWorkspaceListsItsModule();
        var lone = Opened(OneFile);

        await _sync.SyncWorkspaceAsync(CancellationToken.None);
        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);

        var primary = SymbolUri.Root(Root);
        CollectionAssert.AreEqual(new[] { "Module1" }, DefinedUnder(primary).ToArray());
        Assert.IsTrue(_analyzed.All(each => each.Implicit && !Same(each.WorkspaceRoot, primary)), "no project is made of the workspace's");
        CollectionAssert.AreEqual(new[] { "Alpha" }, DefinedUnder(lone.ProjectRoot).ToArray());
    }

    [TestMethod]
    public async Task ClosingADocumentOfNoProject_LetsGoOfItsProject_AndDiscardsNoModuleByItsName()
    {
        await TheWorkspaceListsItsModule();
        var lone = Opened(new Uri(Path.Combine(Elsewhere, "Module1.bas")));
        await _sync.SyncWorkspaceAsync(CancellationToken.None);
        await _sync.SyncDocumentAsync(lone.Id.Uri.ToUri(), CancellationToken.None);

        await _documents.CloseAsync(lone.Id.Uri.ToUri());
        await _sync.SyncWorkspaceAsync(CancellationToken.None);

        Assert.AreEqual(1, _released.Count);
        Assert.IsTrue(Same(_released[0].WorkspaceRoot, lone.ProjectRoot));
        Assert.AreEqual(0, _discarded.Count, "a Module1 of the workspace is another module, and stays in the host");
    }

    [TestMethod]
    public async Task ADocumentOfNoProject_ThatAProjectThenLists_HasItsImplicitProjectLetGoOf()
    {
        var lone = Opened(OneFile);
        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);
        var root = lone.ProjectRoot;

        Assert.IsTrue(await _documents.TryLoadAsync(new TextDocumentIdentifier(OneFile), Root));
        await _sync.SyncWorkspaceAsync(CancellationToken.None);

        Assert.AreEqual(1, _released.Count);
        Assert.IsTrue(Same(_released[0].WorkspaceRoot, root));
        CollectionAssert.Contains(DefinedUnder(SymbolUri.Root(Root)).ToArray(), "Alpha", "it is a module of the project that lists it now");
    }

    // an open module the project that listed it drops is a module of none: addressed from no folder, as one that was never listed is.
    [TestMethod]
    public async Task AnOpenModule_ThatItsProjectDrops_IsAProjectOfItsOwnAtItsOwnAddress()
    {
        await TheWorkspaceListsItsModule();
        _documents.Open(Inside, Text, 1);

        _documents.Leave(new TextDocumentIdentifier(Inside), Root);

        Assert.IsTrue(_documents.TryGetDocument(Inside, out var dropped));
        Assert.IsTrue(dropped.IsLone);
        Assert.AreEqual(0, dropped.WorkspaceRoot.Length, "it is addressed from no folder");
        Assert.IsTrue(Same(dropped.ProjectRoot, SymbolUri.RootOf(Inside, null)), "its project is the one of its own address, and not the workspace's root");
        Assert.AreEqual(0, _documents.GetProjectDocuments(Root).Count());
    }

    // the implicit project references the libraries of the project the host runs: when that project is another, the host's session is composed again.
    [TestMethod]
    public async Task AnImplicitProject_IsComposedAgain_WhenThePrimaryProjectIsAnother()
    {
        Opened(OneFile);
        _projects.Projects.Returns([new WorkspaceProject(Root, new ProjectFile(Root, new RDCoreProject { Name = "First" }))]);
        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);
        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);
        Assert.AreEqual(1, _analyzed.Count, "a project that is what it was is composed once");

        _projects.Projects.Returns([new WorkspaceProject(Root, new ProjectFile(Root, new RDCoreProject { Name = "Second" }))]);
        await _sync.SyncWorkspaceAsync(CancellationToken.None);

        Assert.AreEqual(2, _analyzed.Count);
        Assert.IsTrue(_analyzed.All(each => each.Implicit && Same(each.WorkspaceRoot, RootOfLone(OneFile))));
    }

    // a sync that waited for the hold while the client closed the document composes nothing: its project would be held for the host's lifetime.
    [TestMethod]
    public async Task ASyncOfADocument_ThatTheClientClosedWhileItWaited_ComposesNoProject()
    {
        Opened(OneFile);
        var hold = await _sync.HoldAsync(CancellationToken.None);
        var sync = _sync.SyncDocumentAsync(OneFile, CancellationToken.None);

        await _documents.CloseAsync(OneFile);
        await hold.DisposeAsync();
        await sync;

        Assert.AreEqual(0, _analyzed.Count);
        Assert.AreEqual(0, _defined.Count);
    }

    [TestMethod]
    public async Task WithoutProjectAnalysis_NoProjectIsComposed_AndNothingIsDefinedOfADocumentOfNoProject()
    {
        _host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(DefineSymbols), nameof(SessionDiscard)] });
        Opened(OneFile);

        await _sync.SyncDocumentAsync(OneFile, CancellationToken.None);

        Assert.AreEqual(0, _analyzed.Count);
        Assert.AreEqual(0, _defined.Count);
    }

    private sealed class NoLibraries : IReferencedLibraryService
    {
        public RDCore.SDK.Runtime.Libraries.ReferencedLibraries Libraries => RDCore.SDK.Runtime.Libraries.ReferencedLibraries.None;

        public IReadOnlyList<RDCore.SDK.Model.Symbols.Abstract.Symbol> SymbolsUnder(Uri workspaceRoot) => [];

        public IReadOnlyList<RDCore.SDK.Model.Symbols.Abstract.Symbol> SymbolsOf(Uri workspaceRoot, RDCoreProject project) => [];

        public IReadOnlyList<RDCore.SDK.Model.Symbols.Abstract.Symbol> DescribedSymbolsOf(Uri workspaceRoot, string library) => [];
    }
}
