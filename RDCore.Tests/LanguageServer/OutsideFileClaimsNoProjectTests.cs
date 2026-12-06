using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using System.IO.Abstractions.TestingHelpers;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A file a client opens from outside the workspace's folder, that no project lists, is a module of no project (<c>SymbolUri.RootOf</c>): the workspace
/// does not define it in the host, and no module of the workspace binds its names. A program a shell opens is a module of the workspace's project by what
/// it is.
/// </summary>
[TestClass]
public sealed class OutsideFileClaimsNoProjectTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-outside-ws");
    private static readonly string Elsewhere = Path.Combine(Path.GetTempPath(), "rdcore-outside-elsewhere");

    private static readonly Uri Inside = new(Path.Combine(Root, "Module1.bas"));
    private static readonly Uri BackupCopy = new(Path.Combine(Elsewhere, "Module1.bas"));
    private static readonly Uri Helper = new(Path.Combine(Elsewhere, "Helper.bas"));
    private static readonly Uri ShellProgram = new(Path.Combine(Elsewhere, "Program1.rdc"));

    private const string WorkspaceModule = "Public Sub Foo()\r\nEnd Sub";

    private readonly MockFileSystem _files = new();
    private readonly DocumentStateProvider _state = new(NullLogger<DocumentStateProvider>.Instance);
    private readonly WorkspaceDocumentService _documents;
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IRDCoreClientApp _host = Substitute.For<IRDCoreClientApp>();
    private readonly List<DefineSymbolsParams> _defined = [];
    private readonly List<HostDiscardParams> _discarded = [];
    private readonly SymbolSyncService _sync;

    public OutsideFileClaimsNoProjectTests()
    {
        _documents = new WorkspaceDocumentService(
            _state, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        _documents.Initialize(Root);

        // the parse of each document is of the text it has now.
        _parsing.TryGetCached(Arg.Any<Uri>(), out Arg.Any<ModuleParseResult>()).Returns(call => Parsed((Uri)call[0], call, 1));
        _parsing.TryGetCached(Arg.Any<Uri>(), Arg.Any<int>(), out Arg.Any<ModuleParseResult>()).Returns(call => Parsed((Uri)call[0], call, 2));

        _host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(DefineSymbols), nameof(SessionDiscard)] });
        _host.SendRequestAsync<DefineSymbolsParams, DefineSymbolsResult>(Arg.Any<DefineSymbolsParams>(), Arg.Any<CancellationToken>())
            .Returns(call => { _defined.Add(call.Arg<DefineSymbolsParams>()); return Task.FromResult(new DefineSymbolsResult { Defined = 1 }); });
        _host.SendRequestAsync<HostDiscardParams, DiscardResult>(Arg.Any<HostDiscardParams>(), Arg.Any<CancellationToken>())
            .Returns(call => { _discarded.Add(call.Arg<HostDiscardParams>()); return Task.FromResult(new DiscardResult()); });
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);

        var options = Options.Create(new SdkAppOptions());
        var composer = OneProject.Composer(_documents, _parsing, new NoLibraries(), options);
        _sync = new SymbolSyncService(orchestration, _parsing, _documents, new IntrinsicSymbolResolver(), options,
            NullLogger<SymbolSyncService>.Instance, OneProject.Registry(), composer);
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

    // the workspace's own Module1, as the project lists it.
    private async Task TheWorkspaceListsItsModule()
    {
        _files.AddFile(Inside.LocalPath, new MockFileData(WorkspaceModule));
        var id = new TextDocumentIdentifier(Inside);
        _state.Initialize([id]);
        Assert.IsTrue(await _documents.TryLoadAsync(id));
    }

    private IEnumerable<string> DefinedModules() => _defined.Select(each => each.ModuleName).Distinct(StringComparer.OrdinalIgnoreCase);

    private static string NamesOf(IEnumerable<WorkspaceDocument> documents) => string.Join(",", documents.Select(each => each.Name).Order());

    [TestMethod]
    public async Task ABackupCopyOfAModule_OpenedFromElsewhere_RefusesNoModuleOfTheWorkspace_AndIsNotDefinedInTheHost()
    {
        await TheWorkspaceListsItsModule();
        _documents.Open(BackupCopy, "Public Sub Other()\r\nEnd Sub", 1);

        var refused = ProjectModules.Refused(_documents, _parsing, Root, CancellationToken.None);
        await _sync.SyncWorkspaceAsync(CancellationToken.None);

        Assert.AreEqual(0, refused.Count, "no NameTaken: the project has one Module1");
        var ofModule1 = _defined.Where(each => each.ModuleName == "Module1").ToList();
        Assert.IsTrue(ofModule1.Count > 0, "the workspace's Module1 is defined");
        var names = ofModule1.SelectMany(each => each.Symbols).Select(symbol => symbol.Name).Distinct().Order().ToArray();
        CollectionAssert.AreEqual(new[] { "Foo" }, names, "Module1 is the file of the project, and not the copy");
        Assert.AreEqual(0, _discarded.Count, "nothing of the workspace is taken out of the host");
    }

    [TestMethod]
    public async Task AFileOfAnotherNameOpenedFromElsewhere_IsNoModuleOfTheWorkspace_AsItIsNotWithTheFileClosed()
    {
        await TheWorkspaceListsItsModule();
        await _sync.SyncWorkspaceAsync(CancellationToken.None);
        var closed = DefinedModules().Order().ToArray();
        _defined.Clear();

        _documents.Open(Helper, "Public Sub Hidden()\r\nEnd Sub", 1);
        await _sync.SyncWorkspaceAsync(CancellationToken.None);

        CollectionAssert.AreEqual(closed, DefinedModules().Order().ToArray(), "the host has the modules it has with the file closed");
        Assert.AreEqual("Module1", NamesOf(_documents.GetProjectDocuments(Root)));
        Assert.IsTrue(_documents.TryGetDocument(Helper, out var helper) && helper.Projects.Count == 0 && helper.WorkspaceRoot.Length == 0,
            "it is the client's, a module of no project, and is addressed under its own address");
    }

    [TestMethod]
    public void AFileOpenedFromElsewhere_IsOwnedByNoWorkspaceProject_SoItsFindingsAreThoseOfADocumentOfNoProject()
    {
        _documents.Open(BackupCopy, "Public Sub Other()\r\nEnd Sub", 1);

        Assert.IsTrue(_documents.TryGetDocument(BackupCopy, out var copy));
        Assert.AreEqual(string.Empty, copy.WorkspaceRoot);
        Assert.AreEqual(BackupCopy.AbsoluteUri, copy.ProjectRoot.AbsoluteUri, ignoreCase: true);
        Assert.AreEqual(0, _documents.GetProjectDocuments(Root).Count());
    }

    [TestMethod]
    public async Task AProgramOpenedFromElsewhere_IsAModuleOfTheWorkspacesProject_ByWhatItIs()
    {
        await TheWorkspaceListsItsModule();
        _documents.Open(ShellProgram, "10 Foo\r\n", 1);

        Assert.IsTrue(_documents.TryGetDocument(ShellProgram, out var program));
        Assert.AreEqual(Root, program.WorkspaceRoot);
        CollectionAssert.AreEqual(new[] { Root }, program.Projects.ToArray());
        CollectionAssert.Contains(_documents.GetProjectDocuments(Root).Select(each => each.Name).ToArray(), "Program1");
        await _sync.SyncWorkspaceAsync(CancellationToken.None);
        CollectionAssert.Contains(DefinedModules().ToArray(), "Program1", "the host runs it with the workspace's modules");
    }

    // the project that lists the file the client has open is the one it is addressed from from then on: it is a module of that project in every way.
    [TestMethod]
    public async Task ALoneFileThatTheWorkspacesProjectThenLists_IsDefinedInTheHostAsAModuleOfIt()
    {
        _documents.Open(Helper, "Public Sub Hidden()\r\nEnd Sub", 1);
        var id = new TextDocumentIdentifier(Helper);

        Assert.IsTrue(await _documents.TryLoadAsync(id, Root));
        await _sync.SyncWorkspaceAsync(CancellationToken.None);

        Assert.IsTrue(_documents.TryGetDocument(Helper, out var helper));
        Assert.AreEqual(Root, helper.WorkspaceRoot);
        CollectionAssert.AreEqual(new[] { Root }, helper.Projects.ToArray());
        CollectionAssert.Contains(DefinedModules().ToArray(), "Helper");
    }

    [TestMethod]
    public async Task ALoneFileThatTheWorkspacesProjectThenLists_GetsTheRefusalsOfItsProject()
    {
        await TheWorkspaceListsItsModule();
        _documents.Open(BackupCopy, "Public Sub Other()\r\nEnd Sub", 1);

        Assert.IsTrue(await _documents.TryLoadAsync(new TextDocumentIdentifier(BackupCopy), Root));
        var refused = ProjectModules.Refused(_documents, _parsing, Root, CancellationToken.None);

        CollectionAssert.Contains(refused.Keys.ToArray(), BackupCopy.AbsoluteUri, "two modules of one name are the project's to refuse, the copy's among them");
    }

    [TestMethod]
    public async Task ALoneFileThatAnotherProjectLists_MovesWithItsRenamedFile()
    {
        var other = Path.Combine(Path.GetTempPath(), "rdcore-outside-other");
        var renamed = new Uri(Path.Combine(Elsewhere, "Renamed.bas"));
        _documents.Open(Helper, "Public Sub Hidden()\r\nEnd Sub", 1);
        var id = new TextDocumentIdentifier(Helper);
        Assert.IsTrue(await _documents.TryLoadAsync(id, other));

        Assert.IsTrue(_documents.Move(id, new TextDocumentIdentifier(renamed)));

        Assert.IsTrue(_documents.TryGetDocument(renamed, out var moved));
        Assert.AreEqual(other, moved.WorkspaceRoot);
        Assert.IsFalse(_documents.TryGetDocument(Helper, out _));
    }

    [TestMethod]
    public async Task AFileOfTheWorkspacesFolderTheClientOpens_StaysAModuleOfTheProject()
    {
        await TheWorkspaceListsItsModule();
        var created = new Uri(Path.Combine(Root, "Created.bas"));
        _documents.Open(created, "Public Sub Bar()\r\nEnd Sub", 1);
        _documents.Open(Inside, WorkspaceModule + "\r\n", 2);

        Assert.AreEqual("Created,Module1", NamesOf(_documents.GetProjectDocuments(Root)));
        await _sync.SyncWorkspaceAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "Created", "Module1" }, DefinedModules().ToArray());
    }

    // how the project is composed: among the standard library.
    private sealed class NoLibraries : IReferencedLibraryService
    {
        public RDCore.SDK.Runtime.Libraries.ReferencedLibraries Libraries => RDCore.SDK.Runtime.Libraries.ReferencedLibraries.None;

        public IReadOnlyList<RDCore.SDK.Model.Symbols.Abstract.Symbol> SymbolsUnder(Uri workspaceRoot) => [];

        public IReadOnlyList<RDCore.SDK.Model.Symbols.Abstract.Symbol> SymbolsOf(Uri workspaceRoot, RDCoreProject project) => [];

        public IReadOnlyList<RDCore.SDK.Model.Symbols.Abstract.Symbol> DescribedSymbolsOf(Uri workspaceRoot, string library) => [];
    }
}
