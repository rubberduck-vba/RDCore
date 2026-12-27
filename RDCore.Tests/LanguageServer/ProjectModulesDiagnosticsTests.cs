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
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;
using OmniSharp.Extensions.LanguageServer.Protocol.Serialization;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The analyzers of an extension that read every module of a project at once (<c>rdcore/diagnostics/projectModules</c>) are sent every module of the project
/// in one request, each with its version and its kind, and each finding is one of the module it is in. The request has the syntax trees alone; the semantics
/// follow only to an extension that asks for them, or that does not say (one built on an older SDK). The project is asked again once any module of it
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
    private readonly List<DiagnoseProjectModulesPayload> _sentToOther = [];

    // what the provider answers of each payload: by default, nothing.
    private Func<DiagnoseProjectModulesPayload, IEnumerable<ModuleDiagnostics>> _answer = _ => [];

    // the phases it says it wants the semantics in: by default none; null is an extension that does not say.
    private AnalysisPhase? _semanticsFor = 0;

    // whether a request of its payload fails.
    private Func<DiagnoseProjectModulesPayload, bool> _fails = _ => false;

    private IRDCoreClientApp _provider = default!;

    private WorkspaceDocument Orders { get; set; } = new("src/Orders.cls", Root, OrdersText);

    private WorkspaceDocument Helpers { get; set; } = new("src/Helpers.bas", Root, HelpersText);

    private DocumentDiagnosticsService Sut(IDiagnosticsPublisher? publisher = null, IDisabledDiagnostics? disabled = null)
        => new(_documents, _parsing, _orchestration, Substitute.For<ISymbolSyncService>(), _refresh, NullLogger<DocumentDiagnosticsService>.Instance,
            disabled: disabled, publisher: publisher);

    [TestInitialize]
    public void Setup()
    {
        _parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => new ModuleParser().Parse(call.Arg<Uri>(), call.Arg<Uri>() == Orders.Id.Uri.ToUri() ? OrdersText : HelpersText));

        _provider = Provider("Web", payload =>
        {
            _sent.Add(payload);
            return _fails(payload)
                ? throw new InvalidOperationException("the extension failed")
                : new DiagnoseProjectModulesResult { Modules = new(_answer(payload)), SemanticsFor = _semanticsFor };
        });
        _orchestration.Extensions.Returns([_provider]);
        WorkspaceHas(Orders, Helpers);
    }

    private static IRDCoreClientApp Provider(string title, Func<DiagnoseProjectModulesPayload, DiagnoseProjectModulesResult> answer)
        => ProviderOf(title, payload => Task.FromResult(answer(payload)));

    private static IRDCoreClientApp ProviderOf(string title, Func<DiagnoseProjectModulesPayload, Task<DiagnoseProjectModulesResult>> answer)
    {
        var provider = Substitute.For<IRDCoreClientApp>();
        provider.ExtensionInfo.Returns(new ExtensionInfo
        {
            Name = $"{title}.exe",
            Title = title,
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
            .Returns(call => answer(PlatformJson.Deserialize<DiagnoseProjectModulesPayload>(call.Arg<DiagnoseProjectModulesParams>().Json)));
        return provider;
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
        => payload => !payload.Phase.HasFlag(AnalysisPhase.Static) ? [] : findings.Select(finding => new ModuleDiagnostics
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
        Assert.AreEqual((DocumentUri.FromFileSystemPath(Path.Combine(Root, ProjectFile.FileName)).ToUri(), AnalysisPhase.All), (sent.ProjectFile, sent.Phase));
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
        CollectionAssert.AreEqual(new[] { AnalysisPhase.All }, _sent.Select(sent => sent.Phase).ToArray(), "analyzed once");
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

    // ---- what is sent, and to whom ----

    [TestMethod]
    public async Task AfterAnEdit_EachTreeIsSentOnce_WithoutSemantics_AndTheHostIsAskedOfTheEditedModuleAlone()
    {
        var (third, fourth) = FourModules();
        var host = HostThatProvidesSemantics();
        var sut = Sut();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        _sent.Clear();
        host.ClearReceivedCalls();

        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers, third, fourth);
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        var sent = _sent.Single();
        Assert.AreEqual((false, AnalysisPhase.All, 4), (sent.HasSemantics, sent.Phase, sent.Modules.Count));
        Assert.IsTrue(sent.Modules.All(module => module.Semantics is null));
        Assert.HasCount(1, host.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IRDCoreClientApp.SendRequestAsync)).ToArray());
    }

    // one extension of two asks for the semantics of one phase; it has a check of each kind, and each finding is reported once.
    [TestMethod]
    public async Task OnlyTheExtensionThatAsks_IsSentTheSemantics_OfThePhaseItAsksFor()
    {
        _ = HostThatProvidesSemantics();
        var other = Provider("Other", payload =>
        {
            _sentToOther.Add(payload);
            return new DiagnoseProjectModulesResult
            {
                Modules = new(FindsIn((Orders, payload.HasSemantics == true ? 4 : 1))(payload)),
                SemanticsFor = payload.HasSemantics == false ? AnalysisPhase.Static : 0,
            };
        });
        _orchestration.Extensions.Returns([_provider, other]);

        var result = await Sut().GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        CollectionAssert.AreEqual(new (bool?, AnalysisPhase)[] { (false, AnalysisPhase.All) }, Said(_sent));
        CollectionAssert.AreEqual(new (bool?, AnalysisPhase)[] { (false, AnalysisPhase.All), (true, AnalysisPhase.Static) }, Said(_sentToOther));
        Assert.IsTrue(_sentToOther[1].Modules.All(module => module.Semantics is not null));
        CollectionAssert.AreEqual(new[] { 1, 4 }, LinesOf(result.Diagnostics));
    }

    // an extension built on an older SDK runs every check on whatever it is sent, and answers without saying what it reads.
    [TestMethod]
    public async Task AnOlderExtension_IsSentTheProjectAsBefore_AndWhatItFindsInTheTreesAloneIsNotReported()
    {
        _ = HostThatProvidesSemantics();
        var older = OlderExtension(_sent);
        _orchestration.Extensions.Returns([older]);
        var sut = Sut();

        var first = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        CollectionAssert.AreEqual(
            new (bool?, AnalysisPhase)[] { (false, AnalysisPhase.All), (null, AnalysisPhase.Static), (null, AnalysisPhase.Runtime) }, Said(_sent));
        Assert.IsTrue(_sent.Skip(1).All(payload => payload.Modules.All(module => module.Semantics is not null)));
        _sent.Clear();

        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        var edited = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        CollectionAssert.AreEqual(new (bool?, AnalysisPhase)[] { (null, AnalysisPhase.Static), (null, AnalysisPhase.Runtime) }, Said(_sent));
        CollectionAssert.AreEqual(new[] { 4 }, LinesOf(first.Diagnostics));
        CollectionAssert.AreEqual(new[] { 4 }, LinesOf(edited.Diagnostics));
    }

    // a handler of an older extension may fail on a module with no semantics: what it reads is not known.
    [TestMethod]
    public async Task AnExtensionWhoseTreesRequestFails_StillHasWhatItFindsInTheSemantics_AndIsNotSentTheTreesAgain()
    {
        _ = HostThatProvidesSemantics();
        _semanticsFor = null;
        _fails = payload => payload.HasSemantics == false;
        _answer = FindsIn((Orders, 4));
        var sut = Sut();

        var result = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        _sent.Clear();
        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { 4 }, LinesOf(result.Diagnostics));
        CollectionAssert.AreEqual(new (bool?, AnalysisPhase)[] { (null, AnalysisPhase.Static), (null, AnalysisPhase.Runtime) }, Said(_sent));
    }

    // what it was last sent with the semantics ran the checks that read them alone: once it is no longer sent the trees, it is asked for every check again.
    [TestMethod]
    public async Task AnExtensionWhoseTreesRequestFailsTwice_IsAskedForEveryCheckWithTheSemantics()
    {
        _ = HostThatProvidesSemantics();
        _semanticsFor = AnalysisPhase.Static;
        // the check of the trees finds line 1, the check of the semantics line 4: a request that says nothing of the semantics runs both.
        _answer = payload => payload.HasSemantics switch
        {
            false => FindsIn((Orders, 1))(payload),
            true => FindsIn((Orders, 4))(payload),
            null => FindsIn((Orders, 1), (Orders, 4))(payload),
        };
        var sut = Sut();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        _fails = payload => payload.HasSemantics == false;
        Helpers = Helpers with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        var result = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { 1, 4 }, LinesOf(result.Diagnostics));
    }

    // a client that is pushed to asks for the runtime phase after the static one, and what the trees say may have changed in between.
    [TestMethod]
    public async Task ARuntimePhaseThatFindsSomethingNewInTheTrees_PublishesTheDocumentAgain()
    {
        _answer = FindsIn((Orders, 4));

        await Pushing().GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Runtime, CancellationToken.None);
        var published = await PublishedAsync();

        Assert.AreEqual(Orders.Id.Uri.ToUri(), published.Document);
        CollectionAssert.AreEqual(new[] { 4 }, published.Lines);
    }

    [TestMethod]
    public async Task AnExtensionThatWasRebuilt_IsSentTheTreesAlone_FromTheNextEditOn()
    {
        _semanticsFor = null;
        var sut = Sut();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        // the newer build answers the next request, which says nothing of the semantics: the one after an edit of this kind.
        _semanticsFor = 0;
        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        _sent.Clear();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        Assert.IsEmpty(_sent, "nothing is asked again until something changes");

        Orders = Orders with { Version = 3 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        CollectionAssert.AreEqual(new (bool?, AnalysisPhase)[] { (false, AnalysisPhase.All) }, Said(_sent));
    }

    // a client that is pushed to adds what the runtime phase finds to what the static phase found.
    [TestMethod]
    public async Task ThePhasesAskedApart_SendTheTreesOnce_AndTheirFindingIsOfTheStaticPhase()
    {
        _answer = FindsIn((Orders, 4));
        var sut = Sut();

        var statically = await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Static, CancellationToken.None);
        var running = await sut.GetPhaseAsync(Orders.Id.Uri.ToUri(), AnalysisPhase.Runtime, CancellationToken.None);

        Assert.HasCount(1, _sent);
        CollectionAssert.AreEqual(new[] { 4 }, LinesOf(statically.Diagnostics));
        Assert.IsEmpty(LinesOf(running.Diagnostics));
    }

    // a title is not what tells two extensions apart: a copy of an extension's folder has the same.
    [TestMethod]
    public async Task TwoExtensionsOfOneTitle_BothHaveWhatTheyFindReported()
    {
        var twin = Provider("Web", payload => new DiagnoseProjectModulesResult { Modules = new(FindsIn((Orders, 1))(payload)), SemanticsFor = 0 });
        _answer = FindsIn((Orders, 4));
        _orchestration.Extensions.Returns([_provider, twin]);

        var result = await Sut().GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { 1, 4 }, LinesOf(result.Diagnostics));
    }

    // the extension is rebuilt while a request is waited for: the trees are sent again before a request that says nothing of the semantics is answered.
    [TestMethod]
    public async Task ALateAnswerThatSaysNothing_LeavesAnAnswerToTheTreesSentSince_AsOfItsOwnStamp()
    {
        var pending = new TaskCompletionSource<DiagnoseProjectModulesResult>();
        var held = false;
        AnalysisPhase? says = null;
        var rebuilt = ProviderOf("Web", payload =>
        {
            if (payload.HasSemantics is null && !held)
            {
                held = true;
                return pending.Task;
            }

            // its check of the trees finds the line numbered as the version it was sent.
            var version = payload.Modules.Single(module => module.DocumentUri == Orders.Id.Uri.ToUri()).SourceVersion;
            return Task.FromResult(new DiagnoseProjectModulesResult
            {
                Modules = new(payload.HasSemantics == false ? FindsIn((Orders, version))(payload) : []),
                SemanticsFor = says,
            });
        });
        _orchestration.Extensions.Returns([rebuilt]);
        var sut = Sut();
        var uri = Orders.Id.Uri.ToUri();

        // two requests for the static phase, of the older build: one is waited for, the other waits its turn behind it.
        var first = sut.GetPhaseAsync(uri, AnalysisPhase.Static, CancellationToken.None);
        var second = sut.GetPhaseAsync(uri, AnalysisPhase.Static, CancellationToken.None);
        says = 0;
        await sut.GetPhaseAsync(uri, AnalysisPhase.Runtime, CancellationToken.None);
        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetPhaseAsync(uri, AnalysisPhase.Runtime, CancellationToken.None);
        Orders = Orders with { Version = 3 };
        WorkspaceHas(Orders, Helpers);
        pending.SetResult(new DiagnoseProjectModulesResult());
        await first;
        await second;
        var result = await sut.GetPhaseAsync(uri, AnalysisPhase.Static, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { 3 }, LinesOf(result.Diagnostics));
    }

    // a check that was disabled asks for nothing, and what it found goes.
    [TestMethod]
    public async Task AnExtensionThatStopsAskingForTheSemantics_HasWhatItFoundInThemCleared()
    {
        _semanticsFor = AnalysisPhase.Static;
        _answer = payload => payload.HasSemantics == true ? FindsIn((Orders, 4))(payload) : [];
        var sut = Sut();
        var before = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        _semanticsFor = 0;
        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        var after = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { 4 }, LinesOf(before.Diagnostics));
        Assert.IsEmpty(LinesOf(after.Diagnostics));
    }

    // what every module of a project is looked at for, the modules the project refuses, is looked for once for the project and not once for each.
    [TestMethod]
    public async Task TheModulesOfAProject_ReadEachCachedParseOnce()
    {
        _ = FourModules();
        _parsing.TryGetCached(Arg.Any<Uri>(), out Arg.Any<ModuleParseResult>()).Returns(call =>
        {
            call[1] = new ModuleParser().Parse(call.Arg<Uri>(), HelpersText);
            return true;
        });

        await Sut().ProjectModulesAsync(AnalysisPhase.Static, CancellationToken.None);

        _parsing.Received(4).TryGetCached(Arg.Any<Uri>(), out Arg.Any<ModuleParseResult>());
    }

    // ---- requests that fail ----

    [TestMethod]
    public async Task ARequestThatFailsOnce_KeepsWhatWasFound_AndIsAskedAgain()
    {
        _answer = FindsIn((Orders, 4));
        var sut = Sut();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        _fails = _ => true;
        Helpers = Helpers with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        var failed = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        _fails = _ => false;
        _sent.Clear();
        var again = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { 4 }, LinesOf(failed.Diagnostics));
        Assert.HasCount(1, _sent);
        CollectionAssert.AreEqual(new[] { 4 }, LinesOf(again.Diagnostics));
    }

    [TestMethod]
    public async Task RequestsThatKeepFailing_LoseTheFinding_AndAreNotAskedWithoutEnd()
    {
        _answer = FindsIn((Orders, 4));
        var sut = Sut();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        _fails = _ => true;
        Helpers = Helpers with { Version = 2 };
        WorkspaceHas(Orders, Helpers);

        var pulls = new List<(int[] Lines, int Asked)>();
        for (var pull = 0; pull < 4; pull++)
        {
            _sent.Clear();
            var result = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
            pulls.Add((LinesOf(result.Diagnostics), _sent.Count));
        }

        CollectionAssert.AreEqual(new[] { 4 }, pulls[0].Lines);
        Assert.IsEmpty(pulls[1].Lines);
        Assert.AreEqual(0, pulls[3].Asked);
    }

    [TestMethod]
    public async Task AFindingOfACodeDisabledSince_IsNotKept_WhenTheRequestFails()
    {
        _answer = FindsIn((Orders, 4));
        var disabled = Substitute.For<IDisabledDiagnostics>();
        disabled.Codes.Returns(new HashSet<RDCoreDiagnosticCode>());
        var sut = Sut(disabled: disabled);
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        disabled.Codes.Returns(new HashSet<RDCoreDiagnosticCode> { new("XYZ", 5) });
        _fails = _ => true;
        _refresh.Changed();
        var result = await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        Assert.IsEmpty(LinesOf(result.Diagnostics));
    }

    [TestMethod]
    public async Task OnlyTheExtensionThatFailed_IsAskedAgain()
    {
        var other = Provider("Other", payload =>
        {
            _sentToOther.Add(payload);
            return _sentToOther.Count == 2 ? throw new InvalidOperationException("boom") : new DiagnoseProjectModulesResult { SemanticsFor = 0 };
        });
        _orchestration.Extensions.Returns([_provider, other]);
        var sut = Sut();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        Orders = Orders with { Version = 2 };
        WorkspaceHas(Orders, Helpers);
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        Assert.HasCount(2, _sent);
        Assert.HasCount(3, _sentToOther);
    }

    [TestMethod]
    public async Task AProjectThatWasClosed_IsAskedAgain_WhenItIsOpenedAsItWas()
    {
        var other = new WorkspaceDocument("src/Other.bas", OtherRoot, HelpersText);
        // a document of no project is open beside them, which has no folder.
        var untitled = new WorkspaceDocument(new Uri("untitled:Untitled-1"), HelpersText);
        WorkspaceHas(Orders, Helpers, other, untitled);
        var sut = Sut();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        WorkspaceHas(other, untitled);
        await sut.GetAsync(other.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);
        WorkspaceHas(Orders, Helpers, other, untitled);
        _sent.Clear();
        await sut.GetAsync(Orders.Id.Uri.ToUri(), previousResultId: null, CancellationToken.None);

        Assert.HasCount(1, _sent);
    }

    private static (bool?, AnalysisPhase)[] Said(List<DiagnoseProjectModulesPayload> sent)
        => [.. sent.Select(payload => (payload.HasSemantics, payload.Phase))];

    private (WorkspaceDocument Third, WorkspaceDocument Fourth) FourModules()
    {
        var third = new WorkspaceDocument("src/Third.bas", Root, HelpersText);
        var fourth = new WorkspaceDocument("src/Fourth.bas", Root, HelpersText);
        WorkspaceHas(Orders, Helpers, third, fourth);
        _documents.GetProjectDocuments(Root).Returns([Orders, Helpers, third, fourth]);
        return (third, fourth);
    }

    private IRDCoreClientApp HostThatProvidesSemantics()
    {
        var host = Substitute.For<IRDCoreClientApp>();
        host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(SemanticAnalysis)] });
        var module = new ModuleSemanticsDto(new Uri("file://rdcore-test#Mod1"), true, [], [], []);
        host.SendRequestAsync<HostSemanticsParams, HostSemanticsResult>(Arg.Any<HostSemanticsParams>(), Arg.Any<CancellationToken>())
            .Returns(new HostSemanticsResult { Json = PlatformJson.Serialize(new SemanticsPayload([module])) });
        _orchestration.RuntimeEnvironment.Returns(host);
        return host;
    }

    // what RDCore.SDK 0.6.1-alpha writes: the result it had then, which had the modules alone.
    private sealed record OlderResult
    {
        public Container<ModuleDiagnostics> Modules { get; init; } = new();
    }

    // it finds something at line 4 of a module it has the semantics of, and at line 9 of one it has not.
    private IRDCoreClientApp OlderExtension(List<DiagnoseProjectModulesPayload> sent) => Provider("Older", payload =>
    {
        sent.Add(payload);
        var line = payload.Modules.All(module => module.Semantics is not null) ? 4 : 9;
        var json = LspSerializer.Instance.SerializeObject(new OlderResult { Modules = new(FindsIn((Orders, line))(payload)) });
        return LspSerializer.Instance.DeserializeObject<DiagnoseProjectModulesResult>(json);
    });
}
