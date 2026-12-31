using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The invalid modules of a project (two of one name, MS-VBAL §4.2) are found once for each state of the workspace, and found again after every change of a
/// document or of a parse that is kept.
/// </summary>
[TestClass]
public sealed class RefusedModulesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-refused-ws");
    private static readonly string OtherRoot = Path.Combine(Path.GetTempPath(), "rdcore-refused-other");

    private readonly MockFileSystem _files = new();
    private readonly DocumentStateProvider _states = new(NullLogger<DocumentStateProvider>.Instance);
    private readonly WorkspaceDocumentService _documents;
    private readonly ParsingClientService _parsing;
    private readonly RefusedModules _sut;

    public RefusedModulesTests()
    {
        _documents = new WorkspaceDocumentService(_states, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        _documents.Initialize(Root);

        var parser = Substitute.For<IRDCoreClientApp>();
        parser.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs(call =>
        {
            var request = call.Arg<ParseDocumentParams>();
            return PlatformJsonEnvelope.Of(new ModuleParser().Parse(request.DocumentUri!, request.Fragment ?? string.Empty));
        });
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.ParsingService.Returns(parser);
        _parsing = new ParsingClientService(orchestration, _documents, NullLogger<ParsingClientService>.Instance);
        _sut = new RefusedModules(_documents, _parsing);
    }

    private static Uri UriOf(string file, string? root = null) => DocumentUri.FromFileSystemPath(Path.Combine(root ?? Root, file)).ToUri();

    private static TextDocumentIdentifier IdOf(string file) => new(UriOf(file));

    private static string Named(string name) => $"Attribute VB_Name = \"{name}\"\r\nPublic Sub Run()\r\nEnd Sub\r\n";

    private async Task OpenAsync(string file, string name)
    {
        _documents.Open(UriOf(file), Named(name), 1);
        _ = await _parsing.ParseDocumentAsync(UriOf(file), CancellationToken.None);
    }

    private void Rename(string file, string name, int version)
        => Assert.AreEqual(DocumentChangeOutcome.Applied,
            _documents.Change(UriOf(file), version, [new TextDocumentContentChangeEvent { Text = Named(name) }]));

    private string Refused(string? root = null)
        => string.Join(",", _sut.Of(root ?? Root, CancellationToken.None).Keys.Select(uri => Path.GetFileName(new Uri(uri).LocalPath)).Order());

    [TestMethod]
    public async Task TheyAreFoundOnce_WhileNothingChanges()
    {
        await OpenAsync("A.bas", "A");
        await OpenAsync("B.bas", "A");

        var first = _sut.Of(Root, CancellationToken.None);

        Assert.HasCount(2, first);
        Assert.AreSame(first, _sut.Of(Root, CancellationToken.None), "found again though nothing changed");
    }

    [TestMethod]
    public async Task ASecondModuleOfOneName_IsRefusedAtOnce_AndNoLongerOnceItIsRenamed()
    {
        await OpenAsync("A.bas", "A");
        await OpenAsync("B.bas", "B");
        Assert.AreEqual("", Refused());

        // asked between the edit and its parse as well: what is found then is of the parse before it, and must not stay once the new one is kept.
        Rename("B.bas", "A", 2);
        _ = Refused();
        _ = await _parsing.ParseDocumentAsync(UriOf("B.bas"), CancellationToken.None);
        Assert.AreEqual("A.bas,B.bas", Refused());

        Rename("B.bas", "B", 3);
        _ = Refused();
        _ = await _parsing.ParseDocumentAsync(UriOf("B.bas"), CancellationToken.None);
        Assert.AreEqual("", Refused());
    }

    [TestMethod]
    public async Task ASecondModuleOfOneName_IsNoLongerRefused_OnceItsFileIsAnOtherFileOfTheProject()
    {
        await OpenAsync("A.bas", "A");
        await OpenAsync("B.bas", "A");
        Assert.AreEqual("A.bas,B.bas", Refused());

        _documents.SetOtherFiles([IdOf("B.bas")]);

        Assert.AreEqual("", Refused());
    }

    [TestMethod]
    public async Task EachProjectHasItsOwn()
    {
        await OpenAsync("A.bas", "A");
        await OpenAsync("B.bas", "A");
        _files.AddFile(Path.Combine(OtherRoot, "C.bas"), new MockFileData(Named("A")));
        var other = UriOf("C.bas", OtherRoot);
        _states.Track(new TextDocumentIdentifier(other));
        Assert.IsTrue(await _documents.TryLoadAsync(new TextDocumentIdentifier(other), OtherRoot));
        _ = await _parsing.ParseDocumentAsync(other, CancellationToken.None);

        Assert.AreEqual("A.bas,B.bas", Refused());
        Assert.AreEqual("", Refused(OtherRoot));
    }

    // the state is read before the modules are: an edit that comes while they are read is another state, though what was found is not of it.
    [TestMethod]
    public void AChangeMadeWhileTheyAreFound_IsSeenByTheNextRequest()
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        var changes = 0L;
        documents.Changes.Returns(_ => changes);
        documents.GetAllDocuments().Returns(_ =>
        {
            changes = 1;
            return [];
        });
        var sut = new RefusedModules(documents, parsing);

        var during = sut.Of(Root, CancellationToken.None);

        Assert.AreNotSame(during, sut.Of(Root, CancellationToken.None), "what was found before the change was kept as if it were found after it");
    }

    public static IEnumerable<object[]> Writes =>
    [
        ["opened", (RefusedModulesTests test) => { test._documents.Open(UriOf("New.bas"), Named("New"), 1); return Task.CompletedTask; }],
        ["edited", (RefusedModulesTests test) => { test.Rename("A.bas", "Other", 2); return Task.CompletedTask; }],
        ["saved with another text", (RefusedModulesTests test) => { Assert.IsTrue(test._documents.Saved(UriOf("A.bas"), Named("Other"))); return Task.CompletedTask; }],
        ["closed, its file read again", (RefusedModulesTests test) => test._documents.CloseAsync(UriOf("A.bas"))],
        ["closed, with no file", (RefusedModulesTests test) => test._documents.CloseAsync(UriOf("NoFile.bas"))],
        ["loaded", async (RefusedModulesTests test) =>
        {
            test._states.Track(IdOf("Loaded.bas"));
            Assert.IsTrue(await test._documents.TryLoadAsync(IdOf("Loaded.bas")));
        }],
        ["listed by another project", async (RefusedModulesTests test) => Assert.IsTrue(await test._documents.TryLoadAsync(IdOf("A.bas"), OtherRoot))],
        ["left by its project", (RefusedModulesTests test) => { test._documents.Leave(IdOf("A.bas"), Root); return Task.CompletedTask; }],
        ["moved", (RefusedModulesTests test) => { Assert.IsTrue(test._documents.Move(IdOf("A.bas"), IdOf("Moved.bas"))); return Task.CompletedTask; }],
        ["a document module", (RefusedModulesTests test) =>
        {
            test._documents.SetDocumentModules(Root, [KeyValuePair.Create(IdOf("A.bas"), default(DocClassType))]);
            return Task.CompletedTask;
        }],
        ["another companion", (RefusedModulesTests test) =>
        {
            test._files.AddFile(Path.Combine(Root, "Form.xaml"), new MockFileData("<Form />"));
            Assert.IsTrue(test._documents.ReloadCompanion(IdOf("Form.rdform")));
            return Task.CompletedTask;
        }],
    ];

    [TestMethod]
    [DynamicData(nameof(Writes))]
    public async Task EveryWriteOfADocument_IsAnotherState(string what, Func<RefusedModulesTests, Task> write)
    {
        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData(Named("A")));
        _files.AddFile(Path.Combine(Root, "Loaded.bas"), new MockFileData(Named("Loaded")));
        _files.AddFile(Path.Combine(Root, "Form.rdform"), new MockFileData(Named("Form")));
        await OpenAsync("A.bas", "A");
        await OpenAsync("NoFile.bas", "NoFile");
        await OpenAsync("Form.rdform", "Form");
        var before = _documents.Changes;

        await write(this);

        Assert.AreNotEqual(before, _documents.Changes, $"a document {what} left the state as it was");
    }

    // what a pull needs of the whole project is read once for all its modules: the module that is not pulled is looked at for no other reason.
    [TestMethod]
    public async Task ThePullsOfTwoModules_ReadTheProjectOnce()
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        WorkspaceDocument[] modules = [.. new[] { "A", "B", "Unasked" }.Select(name => new WorkspaceDocument($"{name}.bas", Root, Named(name)))];
        documents.GetAllDocuments().Returns(modules);
        foreach (var module in modules)
        {
            var uri = module.Id.Uri.ToUri();
            var parse = new ModuleParser().Parse(uri, module.Text);
            documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = module; return true; });
            documents.TryGetModule(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = module; return true; });
            parsing.TryGetCached(uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = parse; return true; });
            parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(parse);
        }

        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.Extensions.Returns([]);
        var diagnostics = new DocumentDiagnosticsService(documents, parsing, orchestration, Substitute.For<ISymbolSyncService>(), new WorkspaceRefresh(TimeSpan.Zero),
            NullLogger<DocumentDiagnosticsService>.Instance, refusedModules: new RefusedModules(documents, parsing));

        _ = await diagnostics.GetAsync(modules[0].Id.Uri.ToUri(), null, CancellationToken.None);
        _ = await diagnostics.GetAsync(modules[1].Id.Uri.ToUri(), null, CancellationToken.None);

        parsing.Received(1).TryGetCached(modules[2].Id.Uri.ToUri(), out Arg.Any<ModuleParseResult>());
    }

    [TestMethod]
    public async Task TheServerHasOne_ForItsPullsAndItsSync()
    {
        await using var platform = new InProcessPlatform(
            InProcessPlatform.ProjectsOf(("Game", [], null, "Rules", "Public Sub Run() | End Sub")), "Game", runsOneProgram: false);

        Assert.IsNotNull(platform.Services.GetService<RefusedModules>());
    }
}
