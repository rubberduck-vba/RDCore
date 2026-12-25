using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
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
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

// the core extension is not asked twice about the same: these count what each provider is asked.
[TestClass]
public sealed class KeptDiagnosticsAnswersTests
{
    private const string Text = "Public Sub Foo()\r\nEnd Sub";
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-kept-ws");
    private static readonly Uri Module = new("file://rdcore-test#Mod1");

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly IPlatformOrchestrationService _orchestration = Substitute.For<IPlatformOrchestrationService>();
    private readonly IDisabledDiagnostics _disabled = Substitute.For<IDisabledDiagnostics>();
    private readonly IWorkspaceProjects _projects = Substitute.For<IWorkspaceProjects>();
    private readonly ILiveSettings _live = Substitute.For<ILiveSettings>();
    private readonly WorkspaceRefresh _refresh = new(TimeSpan.Zero);
    private readonly DocumentDiagnosticsService _sut;
    private SemanticsPayload _semantics = new([new ModuleSemanticsDto(Module, true, [], [], [])]);
    private WorkspaceDocument _document = null!;

    public KeptDiagnosticsAnswersTests()
    {
        var host = Substitute.For<IRDCoreClientApp>();
        host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(SemanticAnalysis)] });
        host.SendRequestAsync<HostSemanticsParams, HostSemanticsResult>(Arg.Any<HostSemanticsParams>(), Arg.Any<CancellationToken>())
            .Returns(_ => new HostSemanticsResult { Json = PlatformJson.Serialize(_semantics) });
        _orchestration.RuntimeEnvironment.Returns(host);
        _disabled.Codes.Returns(new HashSet<RDCoreDiagnosticCode>());
        _projects.Projects.Returns([]);
        Says();
        _sut = new DocumentDiagnosticsService(_documents, _parsing, _orchestration, Substitute.For<ISymbolSyncService>(), _refresh,
            NullLogger<DocumentDiagnosticsService>.Instance, disabled: _disabled, projects: _projects, live: _live);
        Holds(1);
        Parses(Text);
    }

    // the live settings as the language server holds them, which is what it answers an extension that asks for them.
    private void Says(params string[] keys)
        => _live.Current.Returns(keys.ToDictionary(key => key, _ => "value"));

    private void Holds(int version)
    {
        var document = new WorkspaceDocument("src/Mod1.bas", Root, Text, version);
        _document = document;
        _documents.GetAllDocuments().Returns([document]);
        _documents.TryGetDocument(document.Id.Uri.ToUri(), out Arg.Any<WorkspaceDocument>())
            .Returns(call => { call[1] = document; return true; });
    }

    private void Parses(string text)
        => _parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(new ModuleParser().Parse(TestUri.TestModuleUri(), text));

    private void References(params string[] names)
        => _projects.Projects.Returns([new WorkspaceProject(Root, new ProjectFile(Root, new RDCoreProject
        {
            References = [.. names.Select(name => new RDCoreReference { Name = name })],
            Modules = [new RDCoreModule { RelativeUri = "src/Mod1.bas" }],
        }))]);

    private static Diagnostic Found(string code) => new()
    {
        Code = new DiagnosticCode(code),
        Source = "RDCore",
        Message = code,
        Range = new Range(new Position(0, 0), new Position(0, 4)),
    };

    private static DiagnoseDocumentResult Answer(params Diagnostic[] found) => new() { Diagnostics = found, SourceVersion = 1 };

    // the platform bundles the core extension; any other is another publisher's, whatever it calls itself.
    private IRDCoreClientApp Provider(bool isCore, string code, string title = "RDCore.Diagnostics")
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
            Capabilities = [new PlatformExtensionServerCapability(nameof(DiagnoseDocument))],
            DiagnosticPrefix = code[..3],
            IsCoreExtension = isCore,
        });
        var run = new PlatformInitializeResult();
        provider.PlatformInfo.Returns(run);
        provider.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        provider.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(Arg.Any<DiagnoseDocumentParams>(), Arg.Any<CancellationToken>())
            .Returns(Answer(Found(code)));
        return provider;
    }

    private IRDCoreClientApp Core()
    {
        var core = Provider(isCore: true, "RDC00001");
        _orchestration.Extensions.Returns([core]);
        return core;
    }

    private static int Asked(IRDCoreClientApp provider)
        => provider.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IRDCoreClientApp.SendRequestAsync));

    private async Task<IEnumerable<string?>> PullAsync(AnalysisPhase phase = AnalysisPhase.Static)
    {
        var result = await _sut.GetPhaseAsync(_document.Id.Uri.ToUri(), phase, CancellationToken.None);
        return result.Diagnostics.Select(diagnostic => diagnostic.Code?.String);
    }

    [TestMethod]
    public async Task APullAfterTheWorkspaceChanged_WithTheSameInput_IsAnsweredWithWhatWasFound()
    {
        var core = Core();
        await PullAsync();
        _refresh.Changed();

        var again = await PullAsync();

        Assert.AreEqual(1, Asked(core));
        CollectionAssert.AreEqual(new[] { "RDC00001" }, again.ToArray());
    }

    [TestMethod]
    [DataRow("semantics")]
    [DataRow("disabled code")]
    [DataRow("version")]
    [DataRow("text")]
    [DataRow("references")]
    [DataRow("phase")]
    [DataRow("run of the extension")]
    [DataRow("settings")]
    [DataRow("closed")]
    public async Task APullWithSomethingElseToSay_AsksAgain(string changed)
    {
        References("A");
        var core = Core();
        await PullAsync();
        _refresh.Changed();
        var phase = AnalysisPhase.Static;
        switch (changed)
        {
            case "semantics":
                _semantics = new([new ModuleSemanticsDto(Module, false, [], [], [])]);
                break;
            case "disabled code":
                _disabled.Codes.Returns(new HashSet<RDCoreDiagnosticCode> { new(RDCoreDiagnosticCode.CorePrefix, 2) });
                break;
            case "version":
                Holds(2);
                break;
            case "text":
                Parses("Public Sub Bar()\r\nEnd Sub");
                break;
            case "references":
                References("A", "B");
                break;
            case "phase":
                phase = AnalysisPhase.Runtime;
                break;
            case "run of the extension":
                var restarted = new PlatformInitializeResult();
                core.PlatformInfo.Returns(restarted);
                break;
            case "settings":
                _sut.Forget();
                break;
            case "closed":
                _sut.Forget(_document.Id.Uri.ToUri());
                break;
        }

        await PullAsync(phase);

        Assert.AreEqual(2, Asked(core));
    }

    [TestMethod]
    public async Task AnotherDocumentThatIsClosed_LeavesWhatWasFoundOfThisOne()
    {
        var core = Core();
        await PullAsync();
        _refresh.Changed();
        _sut.Forget(new Uri("file:///c:/elsewhere/Mod2.bas"));

        await PullAsync();

        Assert.AreEqual(1, Asked(core));
    }

    [TestMethod]
    public async Task AnotherPublishersExtension_IsAskedEveryTime_WhateverItCallsItself()
    {
        var core = Provider(isCore: true, "RDC00001");
        var other = Provider(isCore: false, "XYZ00001", title: "RDCore.Diagnostics");
        _orchestration.Extensions.Returns([core, other]);
        await PullAsync();
        _refresh.Changed();

        var again = await PullAsync();

        Assert.AreEqual((1, 2), (Asked(core), Asked(other)));
        CollectionAssert.AreEquivalent(new[] { "RDC00001", "XYZ00001" }, again.ToArray());
    }

    [TestMethod]
    [DataRow("failed")]
    [DataRow("cancelled")]
    [DataRow("no diagnostics")]
    public async Task WhatDidNotAnswer_IsAskedAgain(string how)
    {
        var core = Core();
        var request = core.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(Arg.Any<DiagnoseDocumentParams>(), Arg.Any<CancellationToken>());
        switch (how)
        {
            case "failed":
                request.ThrowsAsync(new InvalidOperationException("down"));
                break;
            case "cancelled":
                request.ThrowsAsync(new OperationCanceledException());
                break;
            default:
                request.Returns(new DiagnoseDocumentResult { Diagnostics = null!, SourceVersion = 1 });
                break;
        }

        try
        {
            await PullAsync();
        }
        catch (OperationCanceledException)
        {
        }

        core.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(Arg.Any<DiagnoseDocumentParams>(), Arg.Any<CancellationToken>())
            .Returns(Answer(Found("RDC00001")));
        _refresh.Changed();

        var again = await PullAsync();

        Assert.AreEqual(2, Asked(core));
        CollectionAssert.AreEqual(new[] { "RDC00001" }, again.ToArray());
    }

    [TestMethod]
    [DataRow("forgotten")]
    [DataRow("restarted")]
    public async Task AnAnswerOnItsWay_WhenTheExtensionChanged_IsNotKept(string how)
    {
        var core = Core();
        var answer = new TaskCompletionSource<DiagnoseDocumentResult>();
        core.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(Arg.Any<DiagnoseDocumentParams>(), Arg.Any<CancellationToken>())
            .Returns(answer.Task);
        var pull = PullAsync();
        Assert.AreEqual(1, Asked(core), "the question is on its way");
        if (how == "forgotten")
        {
            _sut.Forget();
        }
        else
        {
            var restarted = new PlatformInitializeResult();
            core.PlatformInfo.Returns(restarted);
        }

        answer.SetResult(Answer(Found("RDC00001")));
        await pull;
        _refresh.Changed();

        await PullAsync();

        Assert.AreEqual(2, Asked(core));
    }

    [TestMethod]
    public async Task TextTheClientSupplied_IsAskedAboutEveryTime()
    {
        var core = Core();
        _parsing.ParseFragmentLiveAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ModuleParser().Parse(TestUri.TestModuleUri(), Text));
        var fragment = new Uri("file://rdcore-test#Program");

        await _sut.AnalyzeFragmentAsync(fragment, Text, CancellationToken.None);
        await _sut.AnalyzeFragmentAsync(fragment, Text, CancellationToken.None);

        Assert.AreEqual(2, Asked(core));
    }

    // every part of what is sent is part of what is compared.
    [TestMethod]
    public void WhatIsCompared_DiffersWithEachPartOfWhatIsSent()
    {
        var parse = new ModuleParser().Parse(TestUri.TestModuleUri(), Text);
        var sent = new DiagnoseDocumentPayload(Module, 1, parse, _semantics.Modules[0], AnalysisPhase.Static)
        {
            ModuleKind = ModuleType.StdModule,
            ModuleName = "Mod1",
        };
        DiagnoseDocumentPayload[] others =
        [
            sent with { DocumentUri = new Uri("file://rdcore-test#Mod2") },
            sent with { SourceVersion = 2 },
            sent with { ParseResult = new ModuleParser().Parse(TestUri.TestModuleUri(), "Public Sub Bar()\r\nEnd Sub") },
            sent with { Semantics = null },
            sent with { Phase = AnalysisPhase.Runtime },
            sent with { DisabledCodes = [new RDCoreDiagnosticCode(RDCoreDiagnosticCode.CorePrefix, 2)] },
            sent with { ModuleKind = ModuleType.ClassModule },
            sent with { ModuleName = "Mod2" },
            sent with { BelongsToNoProject = true },
        ];
        Assert.AreEqual(typeof(DiagnoseDocumentPayload).GetProperties().Length, others.Length, "a new part of the payload needs its row");
        static byte[] InputOf(DiagnoseDocumentPayload payload, params RDCoreReference[] references)
            => KeptAnswers.InputOf(PlatformJson.Serialize(payload), references);
        var kept = InputOf(sent);

        CollectionAssert.AreEqual(kept, InputOf(sent with { }));
        foreach (var other in others)
        {
            CollectionAssert.AreNotEqual(kept, InputOf(other));
        }

        CollectionAssert.AreNotEqual(kept, InputOf(sent, new RDCoreReference { Name = "A" }));
    }

    // one answer for each provider, document, module and phase: a module the document no longer declares, and a document there is no more, hold nothing.
    [TestMethod]
    [DataRow("module")]
    [DataRow("document")]
    public void WhatIsGone_IsNotHeld(string gone)
    {
        var kept = new KeptAnswers();
        var provider = Substitute.For<IRDCoreClientApp>();
        var run = new PlatformInitializeResult();
        var question = new KeptAnswers.Question(provider, new Uri("file:///c:/ws/Forms.bas"), "file:///c:/ws/Forms.bas#One", AnalysisPhase.Static);
        kept.Keep(question, kept.Epoch, [1], run, []);
        Assert.IsNotNull(kept.Find(question, [1], run));

        if (gone == "module")
        {
            kept.Declares(question.Document, new HashSet<string> { "file:///c:/ws/Forms.bas#Two" });
        }
        else
        {
            kept.Drop(question.Document);
        }

        Assert.IsNull(kept.Find(question, [1], run));
    }

    [TestMethod]
    public async Task ADocumentThatIsNoMore_IsLetGo_AtTheFirstRequestAfterTheWorkspaceChanged()
    {
        var core = Core();
        var first = _document;
        await PullAsync();
        var second = new WorkspaceDocument("src/Mod2.bas", Root, Text, 1);
        _documents.TryGetDocument(second.Id.Uri.ToUri(), out Arg.Any<WorkspaceDocument>())
            .Returns(call => { call[1] = second; return true; });
        _documents.TryGetDocument(first.Id.Uri.ToUri(), out Arg.Any<WorkspaceDocument>()).Returns(false);
        _refresh.Changed();
        _document = second;
        await PullAsync();
        Holds(1);
        _refresh.Changed();

        await PullAsync();

        Assert.AreEqual(3, Asked(core));
    }

    // the extension takes a change of its settings at a time nothing says: with one of its settings said, nothing it answers is kept.
    [TestMethod]
    [DataRow("Diagnostics:ForStep", 2)]
    [DataRow("diagnostics:meaningfulNames:allowedNames:0", 2)]
    [DataRow("Formatting:IndentSpaces", 1)]
    public async Task WithASettingOfTheExtensionsSaid_ItIsAskedEveryTime(string key, int asked)
    {
        Says(key);
        var core = Core();
        await PullAsync();
        _refresh.Changed();

        await PullAsync();

        Assert.AreEqual(asked, Asked(core));
    }

    [TestMethod]
    public async Task ASettingOfTheExtensionsSaidAndTakenAway_WithNoRequestBetween_HasItAskedEveryTime()
    {
        var core = Core();
        await PullAsync();
        Says("Diagnostics:ForStep");
        _sut.Forget();
        Says();
        _sut.Forget();
        _refresh.Changed();
        await PullAsync();
        _refresh.Changed();

        await PullAsync();

        Assert.AreEqual(3, Asked(core));
    }

    // the first look reads the settings as they were, and ends after a change of them was looked at.
    [TestMethod]
    public async Task ALookThatEndsLate_UndoesNothing()
    {
        var core = Core();
        var reads = 0;
        _live.Current.Returns(_ =>
        {
            if (reads++ > 0)
            {
                return new Dictionary<string, string> { ["Diagnostics:ForStep"] = "value" };
            }

            _sut.Forget();
            var meanwhile = PullAsync();
            Assert.IsTrue(meanwhile.IsCompletedSuccessfully, "nothing here waits");
            return new Dictionary<string, string>();
        });
        await PullAsync();
        _refresh.Changed();

        await PullAsync();

        Assert.AreEqual(3, Asked(core));
    }

    // taken away, it may still be what the extension has.
    [TestMethod]
    public async Task ASettingOfTheExtensionsThatWasSaidAndIsNoMore_StillHasItAskedEveryTime()
    {
        var core = Core();
        await PullAsync();
        foreach (var said in new[] { new[] { $"{RDCore.Diagnostics.DiagnosticsOptions.Section}:ForStep" }, [] })
        {
            Says(said);
            _sut.Forget();
            _refresh.Changed();
            await PullAsync();
        }

        _refresh.Changed();
        await PullAsync();

        Assert.AreEqual(4, Asked(core));
    }

    [TestMethod]
    public async Task ASettingsChange_HasTheExtensionsAskedAgain_BeforeAndAfterTheyAreTold()
    {
        var diagnostics = Substitute.For<IDocumentDiagnosticsService>();
        var app = CoreLanguageServerAppForSettings.Create(diagnostics, _orchestration);

        await CoreLanguageServerAppForSettings.ChangeSettingsAsync(app);

        diagnostics.Received(2).Forget(null);
    }
}
