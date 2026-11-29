using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.LanguageServer;

// rdcore/workspace/modules: an extension that declares the WorkspaceModules platform service is answered each project's modules, as the static phase has
// them, once the workspace is defined; one that does not is refused, and nothing is parsed for it.
[TestClass]
public sealed class ExtensionWorkspaceModulesHandlerTests
{
    private readonly IDocumentDiagnosticsService _diagnostics = Substitute.For<IDocumentDiagnosticsService>();
    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();

    private static readonly DiagnoseProjectModulesPayload Project = new(new Uri("file:///C:/Workspace/project.rdproj"), new RDCoreProject(), []);

    public ExtensionWorkspaceModulesHandlerTests()
    {
        _documents.WorkspaceRoot.Returns("C:/Workspace");
        _diagnostics.ProjectModulesAsync(AnalysisPhase.Static, Arg.Any<CancellationToken>()).Returns([Project]);
    }

    private static ExtensionInfo Extension(params string[] services) => new()
    {
        Name = "RDCore.UnitTesting.exe",
        Title = "RDCore.UnitTesting",
        Version = new Version(1, 0),
        Publisher = "",
        PublisherWebUrl = "",
        Description = "",
        FileHash = "",
        Capabilities = [],
        PlatformServices = services,
    };

    private ExtensionWorkspaceModulesHandler Handler(ExtensionInfo extension) => new(new ExtensionConnection(extension), _diagnostics, _documents, _symbols);

    [TestMethod]
    public async Task ADeclaredExtension_IsAnsweredEachProjectsModules_OnceTheWorkspaceIsDefined()
    {
        var answer = await Handler(Extension(PlatformService.NameOf<WorkspaceModules>())).Handle(new WorkspaceModulesParams(), CancellationToken.None);

        var project = Assert.ContainsSingle(answer.Unwrap<WorkspaceModulesPayload>().Projects);
        Assert.AreEqual(Project.ProjectFile, project.ProjectFile);
        Received.InOrder(() =>
        {
            _ = _symbols.WorkspaceDefinedAsync(Arg.Any<CancellationToken>());
            _ = _diagnostics.ProjectModulesAsync(AnalysisPhase.Static, Arg.Any<CancellationToken>());
        });
    }

    [TestMethod]
    public async Task AnUndeclaredExtension_IsRefused()
    {
        var refused = await Assert.ThrowsAsync<RpcErrorException>(
            () => Handler(Extension(PlatformService.NameOf<RunProcedures>())).Handle(new WorkspaceModulesParams(), CancellationToken.None));

        Assert.AreEqual(-32803, refused.Code);
        StringAssert.Contains(refused.Message, nameof(WorkspaceModules));
        await _diagnostics.DidNotReceiveWithAnyArgs().ProjectModulesAsync(default, default);
    }
}
