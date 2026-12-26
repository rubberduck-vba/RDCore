using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.CLI.Host.Handlers;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.LanguageServer;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Runtime.Semantics;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A class the client created and has open, its file empty on disk (Generate From Use makes one so): once the language server reloads for
/// <c>workspace/didCreateFiles</c>, the environment host has it as the class its buffer says it is, with its default instance.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class CreatedFileHostReloadTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-created-kind-ws");

    private const string Program = "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nEnd Sub\r\n";

    private const string Foo = "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"Foo\"\r\n"
        + "Attribute VB_PredeclaredId = True\r\nPublic Sub Bar()\r\nEnd Sub\r\n";

    private readonly MockFileSystem _files = new();
    private readonly IServerStateProvider _state = Substitute.For<IServerStateProvider>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();
    private readonly IRDCoreClientApp _host = Substitute.For<IRDCoreClientApp>();
    private readonly DocumentStateProvider _documentStates = new(NullLogger<DocumentStateProvider>.Instance);
    private readonly WorkspaceDocumentService _documents;
    private readonly ProjectFileService _projectFiles;
    private readonly WorkspaceFileOperationService _operations;
    private readonly EnvironmentSessionProvider _session;

    public CreatedFileHostReloadTests()
    {
        _files.AddFile(Path.Combine(Root, "Program.bas"), new MockFileData(Program));
        _files.AddFile(Path.Combine(Root, "Foo.cls"), new MockFileData(string.Empty));
        _files.AddFile(Path.Combine(Root, ProjectFile.FileName), new MockFileData(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject
        {
            Name = "Program",
            Modules = [new RDCoreModule { RelativeUri = "Program.bas" }],
        }))));

        // the environment host: the real session and the real handler of the reload, over the same files.
        _session = new EnvironmentSessionProvider(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), _files,
            NullLogger<EnvironmentSessionProvider>.Instance);
        var reloading = new HostProjectReloadHandler(_session, TestProjectFileLoader.Of(_files),
            Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()), NullLogger<HostProjectReloadHandler>.Instance);
        _host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(ProjectReload)] });
        _host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .Returns(call => reloading.Handle((HostProjectReloadParams)call[0], CancellationToken.None));

        _state.State.Returns(ServerState.Running);
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);
        _parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse((Uri)call[0], "Public Sub Foo()\r\nEnd Sub")));

        _projectFiles = new ProjectFileService(NullLogger<ProjectFileService>.Instance, _files.Path, _files.File, TestProjectFileLoader.Of(_files),
            () => SupportedLanguages.RDVBA);
        _documents = new WorkspaceDocumentService(_documentStates, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        var projects = new RDCore.LanguageServer.Workspace.Services.WorkspaceProjects(_projectFiles, _files);
        projects.Initialize(Root, [Root], [Root]);
        var workspace = new WorkspaceService(_state, NullLogger<WorkspaceService>.Instance, _files.Path, _files.File, _projectFiles, _documents,
            _documentStates, () => SupportedLanguages.RDVBA, projects, TestProjectFileLoader.Of(_files));
        var reload = new WorkspaceReloadService(_state, _projectFiles, _documents, workspace, _documentStates, _parsing, _symbols, orchestration, _files.Path,
            Substitute.For<IWorkspaceRefresh>(), NullLogger<WorkspaceReloadService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));
        _operations = new WorkspaceFileOperationService(reload, _projectFiles, _files.Path, _files.File, _files.Directory, () => SupportedLanguages.RDVBA, projects,
            Substitute.For<IProjectFileWriter>(), _documents, _documentStates, NullLogger<WorkspaceFileOperationService>.Instance);
    }

    // what the language server does once the host composed its session: every module defined from its document, a class by the kind its buffer says.
    private void DefinesTheWorkspaceFromTheDocuments()
    {
        var define = new DefineSymbolsHandler(_session, Substitute.For<IProjectAnalysisSessions>(), Substitute.For<IErrorDetailsRecorder>(),
            NullLogger<DefineSymbolsHandler>.Instance);
        _symbols.SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true).Returns(async _ =>
        {
            var root = new Uri(_projectFiles.Project.Uri);
            var parsed = _documents.GetAllDocuments().Select(document =>
            {
                var path = Path.Combine(Root, document.RelativePath);
                var parse = new ModuleParser().Parse(new Uri(path), document.Text);
                var name = parse.SyntaxTree?.GetDeclaredName() ?? document.Name;
                return (Uri: new UriBuilder(root) { Fragment = name }.Uri, Name: name, Type: ParsingClientService.ModuleTypeOf(document), Parse: parse);
            }).ToList();
            var resolver = WorkspaceSymbolResolver.Compose(root, parsed.Select(module => (module.Uri, module.Type, module.Parse)),
                new IntrinsicSymbolResolver(), true);
            foreach (var module in parsed)
            {
                var symbols = new SyntaxTreeSymbolProvider(root, module.Uri, module.Type, module.Parse, resolver,
                    withImplicitDeclarations: true).ProvideSymbols();
                await define.Handle(new DefineSymbolsParams
                {
                    WorkspaceRoot = root,
                    ModuleUri = module.Uri,
                    ModuleName = module.Name,
                    ModuleType = module.Type,
                    Symbols = SymbolDescriptorProjector.Project(symbols, module.Uri),
                    Directives = module.Parse.SyntaxTree.GetModuleDirectives(),
                }, CancellationToken.None);
            }

            return true;
        });
    }

    // rdcore/host/project/reload carries the modules of the open documents (HostProjectReloadParams.KnownModules), so the host does not read Foo from the
    // empty file on disk as a standard module.
    [TestMethod]
    public async Task AClassCreatedAndOpenWithItsFileEmptyOnDisk_IsAPredeclaredClassOfTheHostsSession_OnceTheReloadIsDone()
    {
        // the host composed its session at start-up, from the project as it was.
        await _projectFiles.LoadAsync(Root);
        _session.Compose(_projectFiles.Project.ProjectInfo, new Uri(_projectFiles.Project.Uri));
        _documents.Initialize(Root);
        var program = new TextDocumentIdentifier(Path.Combine(Root, "Program.bas"));
        _documentStates.Initialize([program]);
        await _documents.TryLoadAsync(program);
        DefinesTheWorkspaceFromTheDocuments();

        // the client creates Foo.cls with the text of a predeclared class in its buffer, and has not saved it.
        _documents.Open(new Uri(Path.Combine(Root, "Foo.cls")), Foo, version: 1);
        var created = await _operations.CreatedAsync([new Uri(Path.Combine(Root, "Foo.cls"))], CancellationToken.None);
        Assert.IsNotNull(created);
        var reloaded = await created.Completed;

        Assert.IsTrue(reloaded.IsHostComposed);
        var symbols = _session.Session.Symbols;
        Assert.IsTrue(symbols.TryGetModule("Foo", out var module));
        Assert.IsInstanceOfType<VBClassModuleSymbol>(module, "the host's session has a class module for Foo");
        var instance = symbols.Resolver.ResolveValue(
            "Foo", ScopeKind.Module, symbols.TryGetModule("Program", out var program1) ? program1!.Uri : module!.Uri).Symbol;
        Assert.IsInstanceOfType<VBPredeclaredInstanceSymbol>(instance, "Foo is the default instance of the class, as code of every module names it");
    }
}
