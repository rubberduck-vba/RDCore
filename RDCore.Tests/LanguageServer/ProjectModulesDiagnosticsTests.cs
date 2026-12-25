using System.Threading.Channels;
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
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The analyzers of an extension that read every module of a project at once (<c>rdcore/diagnostics/projectModules</c>) are sent every module of the project
/// in one request, each with its version and its kind, and each finding is one of the module it is in. The project is asked again once any module of it
/// changed, and a module whose findings changed though it did not is told again: published to a client that is pushed to, refreshed for one that pulls.
/// </summary>
[TestClass]
public sealed class ProjectModulesDiagnosticsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-projmod-ws");
    private static readonly string OtherRoot = Path.Combine(Path.GetTempPath(), "rdcore-projmod-other");

    private const string OrdersText = "VERSION 1.0 CLASS\r\nBEGIN\r\nEND\r\nAttribute VB_Name = \"OrderService\"\r\nPublic Sub Foo()\r\nEnd Sub\r\n";
    private const string HelpersText = "Public Sub Bar()\r\nEnd Sub\r\n";

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IPlatformOrchestrationService _orchestration = Substitute.For<IPlatformOrchestrationService>();
    private readonly WorkspaceRefresh _refresh = new(TimeSpan.Zero);
    private readonly List<DiagnoseProjectModulesPayload> _sent = [];

    // what the provider answers of each payload: by default, nothing.
    private Func<DiagnoseProjectModulesPayload, IEnumerable<ModuleDiagnostics>> _answer = _ => [];

    private WorkspaceDocument Orders { get; set; } = new("src/Orders.cls", Root, OrdersText);

    private WorkspaceDocument Helpers { get; set; } = new("src/Helpers.bas", Root, HelpersText);

    private DocumentDiagnosticsService Sut(IDiagnosticsPublisher? publisher = null)
        => new(_documents, _parsing, _orchestration, Substitute.For<ISymbolSyncService>(), _refresh, NullLogger<DocumentDiagnosticsService>.Instance,
            publisher: publisher);

    [TestInitialize]
    public void Setup()
    {
        _parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<Uri>() == Orders.Id.Uri.ToUri() ? OrdersText : HelpersText));

        var provider = Substitute.For<IRDCoreClientApp>();
        provider.ExtensionInfo.Returns(new ExtensionInfo
        {
            Name = "Web.exe",
            Title = "Web",
            Version = new Version(1, 0),
            Publisher = "publisher",
            PublisherWebUrl = "https://example.test",
            Description = "desc",
            FileHash = "hash",
            Capabilities = [new PlatformExtensionServerCapability(nameof(DiagnoseProjectModules))],
            DiagnosticPrefix = "XYZ",
        });
        provider.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        provider.SendRequestAsync<DiagnoseProjectModulesParams, DiagnoseProjectModulesResult>(
                Arg.Any<DiagnoseProjectModulesParams>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var payload = PlatformJson.Deserialize<DiagnoseProjectModulesPayload>(call.Arg<DiagnoseProjectModulesParams>().Json);
                _sent.Add(payload);
                return new DiagnoseProjectModulesResult { Modules = new(_answer(payload)) };
            });
        _orchestration.Extensions.Returns([provider]);
        WorkspaceHas(Orders, Helpers);
    }

    private void WorkspaceHas(params WorkspaceDocument[] documents)
    {
        _documents.GetAllDocuments().Returns(documents);
        foreach (var document in documents)
        {
            _documents.TryGetDocument(document.Id.Uri.ToUri(), out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        }
    }

    // the provider's finding at a line of each module named, in the static phase, at the version the module was sent at.
    private static Func<DiagnoseProjectModulesPayload, IEnumerable<ModuleDiagnostics>> FindsIn(params (WorkspaceDocument Module, int Line)[] findings)
        => payload => payload.Phase != AnalysisPhase.Static ? [] : findings.Select(finding => new ModuleDiagnostics
        {
            Document = finding.Module.Id.Uri.ToUri(),
            SourceVersion = payload.Modules.Single(module => module.DocumentUri == finding.Module.Id.Uri.ToUri()).SourceVersion,
            Diagnostics = new(new Diagnostic
            {
                Code = new DiagnosticCode("XYZ00005"),
                Severity = DiagnosticSeverity.Error,
                Message = "Declared twice.",
                Range = new Range(finding.Line, 0, finding.Line, 4),
            }),
        });

    private static int[] LinesOf(IEnumerable<Diagnostic> diagnostics)
        => [.. diagnostics.Where(diagnostic => diagnostic.Code?.String == "XYZ00005").Select(diagnostic => diagnostic.Range.Start.Line)];

    [TestMethod]
    public async Task EachFinding_IsAFindingOfTheModuleItIsIn()
    {
        _answer = FindsIn((Orders, 4), (Helpers, 0));

        var orders = await Sut().GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);
        var helpers = await Sut().GetPhaseAsync(Helpers.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { 4 }, LinesOf(orders.Diagnostics));
        CollectionAssert.AreEqual(new[] { 0 }, LinesOf(helpers.Diagnostics));
    }

    [TestMethod]
    public async Task EveryModuleOfTheProject_IsSentAtOnce_EachWithItsVersionAndItsKind_AndNoneOfAnotherProject()
    {
        Helpers = Helpers with { Version = 3 };
        WorkspaceHas(Orders, Helpers, new WorkspaceDocument("src/Other.bas", OtherRoot, HelpersText));

        await Sut().GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);

        var sent = _sent.Single();
        // the project file is named on the wire the way its modules are: an absolute file: URI on every platform.
        Assert.AreEqual((DocumentUri.FromFileSystemPath(Path.Combine(Root, ProjectFile.FileName)).ToUri(), AnalysisPhase.Static), (sent.ProjectFile, sent.Phase));
        Assert.IsTrue(sent.ProjectFile.IsAbsoluteUri);
        CollectionAssert.AreEquivalent(
            new[] { (Orders.Id.Uri.ToUri(), 1, ModuleType.ClassModule, "OrderService"), (Helpers.Id.Uri.ToUri(), 3, ModuleType.StdModule, "Helpers") },
            sent.Modules.Select(module => (module.DocumentUri, module.SourceVersion, module.ModuleKind!.Value, module.ModuleName)).ToArray());
    }

    // what an extension asks for when no document is diagnosed (rdcore/workspace/modules): the same payload, a project at a time, and no provider is asked.
    [TestMethod]
    public async Task TheModulesOfEachProject_AreThoseAProviderIsSent_AndNoProviderIsAsked()
    {
        Helpers = Helpers with { Version = 3 };
        WorkspaceHas(Orders, Helpers, new WorkspaceDocument("src/Other.bas", OtherRoot, HelpersText));

        var projects = await Sut().ProjectModulesAsync(AnalysisPhase.Static, CancellationToken.None);

        static Uri ProjectFileOf(string root) => DocumentUri.FromFileSystemPath(Path.Combine(root, ProjectFile.FileName)).ToUri();
        CollectionAssert.AreEquivalent(new[] { ProjectFileOf(Root), ProjectFileOf(OtherRoot) }, projects.Select(project => project.ProjectFile).ToArray());
        var root = projects.Single(project => project.ProjectFile == ProjectFileOf(Root));
        Assert.AreEqual(AnalysisPhase.Static, root.Phase);
        CollectionAssert.AreEquivalent(
            new[] { (Orders.Id.Uri.ToUri(), 1, "OrderService"), (Helpers.Id.Uri.ToUri(), 3, "Helpers") },
            root.Modules.Select(module => (module.DocumentUri, module.SourceVersion, module.ModuleName)).ToArray());
        Assert.IsEmpty(_sent);
    }

    [TestMethod]
    public async Task TheProject_IsAskedAgain_OnlyOnceAModuleOfItChanged()
    {
        var sut = Sut();
        await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);
        await sut.GetPhaseAsync(Helpers.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);
        var unchanged = _sent.Count;

        Helpers = Helpers with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);

        Assert.AreEqual(1, unchanged, "asked once for both modules");
        Assert.HasCount(2, _sent);
        Assert.AreEqual(2, _sent[1].Modules.Single(module => module.DocumentUri == Helpers.Id.Uri.ToUri()).SourceVersion);
    }

    [TestMethod]
    public async Task AFindingOfAModuleThatChangedSinceItWasSent_IsDropped()
    {
        _answer = payload => [.. FindsIn((Helpers, 0))(payload).Select(module => module with { SourceVersion = module.SourceVersion - 1 })];
        var sut = Sut();

        await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);
        var helpers = await sut.GetPhaseAsync(Helpers.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);

        Assert.IsEmpty(LinesOf(helpers.Diagnostics));
    }

    [TestMethod]
    public async Task AModuleWhoseFindingsChanged_ThoughItDidNot_IsPublishedAgain_ToAClientThatIsPushedTo_AndClearedWhenTheyAreGone()
    {
        var publications = Channel.CreateUnbounded<IReadOnlyList<Diagnostic>>();
        var publisher = Substitute.For<IDiagnosticsPublisher>();
        publisher.IsEnabled.Returns(true);
        publisher.When(each => each.Publish(Helpers.Id.Uri.ToUri(), Arg.Any<int?>(), Arg.Any<IReadOnlyList<Diagnostic>>()))
            .Do(call => publications.Writer.TryWrite(call.ArgAt<IReadOnlyList<Diagnostic>>(2)));
        var sut = Sut(publisher);

        _answer = FindsIn((Helpers, 0));
        await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);
        var told = await publications.Reader.ReadAsync();

        _answer = _ => [];
        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);
        var cleared = await publications.Reader.ReadAsync();

        CollectionAssert.AreEqual(new[] { 0 }, LinesOf(told));
        Assert.IsEmpty(LinesOf(cleared));
    }

    [TestMethod]
    public async Task ToAClientThatPulls_TheWorkspaceIsRefreshed_WhenAnotherModulesFindingsChanged_AndNotForTheModuleAsked()
    {
        var sut = Sut();
        _answer = FindsIn((Orders, 4));
        var before = _refresh.Generation;
        await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);
        var ownOnly = _refresh.Generation;

        _answer = FindsIn((Orders, 4), (Helpers, 0));
        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);

        Assert.AreEqual(before, ownOnly, "the module asked has its findings in its answer");
        Assert.IsGreaterThan(ownOnly, _refresh.Generation);
    }

    // ---- once the workspace is loaded ----

    // a cap on a hang, not a budget: each wait is on the publication itself.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromSeconds(30);

    private readonly Channel<(Uri Document, int[] Lines)> _published = Channel.CreateUnbounded<(Uri, int[])>();

    private DocumentDiagnosticsService Pushing()
    {
        var publisher = Substitute.For<IDiagnosticsPublisher>();
        publisher.IsEnabled.Returns(true);
        publisher.When(each => each.Publish(Arg.Any<Uri>(), Arg.Any<int?>(), Arg.Any<IReadOnlyList<Diagnostic>>()))
            .Do(call => _published.Writer.TryWrite((call.ArgAt<Uri>(0), LinesOf(call.ArgAt<IReadOnlyList<Diagnostic>>(2)))));
        return Sut(publisher);
    }

    private async Task<(Uri Document, int[] Lines)> PublishedAsync() => await _published.Reader.ReadAsync().AsTask().WaitAsync(SafetyCap);

    // every module that has a finding is told of it though the client has none open, the first of the project as the others.
    [TestMethod]
    public async Task OnceLoaded_EveryModuleWithAFindingOfItsProject_IsPublished_TheFirstOneToo()
    {
        _answer = FindsIn((Orders, 4), (Helpers, 0));

        await Pushing().TellProjectFindingsAsync(CancellationToken.None);
        var published = new[] { await PublishedAsync(), await PublishedAsync() };

        CollectionAssert.AreEquivalent(new[] { Orders.Id.Uri.ToUri(), Helpers.Id.Uri.ToUri() }, published.Select(each => each.Document).ToArray());
        CollectionAssert.AreEqual(new[] { 4 }, published.Single(each => each.Document == Orders.Id.Uri.ToUri()).Lines);
        CollectionAssert.AreEqual(new[] { 0 }, published.Single(each => each.Document == Helpers.Id.Uri.ToUri()).Lines);
        CollectionAssert.AreEqual(new[] { AnalysisPhase.Static, AnalysisPhase.Runtime }, _sent.Select(sent => sent.Phase).ToArray(), "analyzed once");
    }

    // a client that pulls has its projects analyzed by its first pull: the load asks nothing of a provider.
    [TestMethod]
    public async Task OnceLoaded_NothingIsAskedOfAProvider_ForAClientThatPulls()
    {
        _answer = FindsIn((Orders, 4), (Helpers, 0));

        await Sut().TellProjectFindingsAsync(CancellationToken.None);

        Assert.IsEmpty(_sent);
    }

    // a server that stops while a project is analyzed asks nothing more, and tells nothing.
    [TestMethod]
    public async Task OnceTheServerStops_TheAnalysisOfTheProjectsEnds_AndNothingIsPublished()
    {
        using var stopping = new CancellationTokenSource();
        var finds = FindsIn((Orders, 4), (Helpers, 0));
        _answer = payload =>
        {
            stopping.Cancel();
            return finds(payload);
        };

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => Pushing().TellProjectFindingsAsync(stopping.Token));

        Assert.HasCount(1, _sent);
        Assert.IsFalse(_published.Reader.TryRead(out _));
    }
}
