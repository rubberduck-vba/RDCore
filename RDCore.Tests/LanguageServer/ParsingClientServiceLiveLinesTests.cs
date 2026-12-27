using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The language server's parse of a module is of the lines that are live when a block is split by a dead branch (<strong>MS-VBAL §3.4</strong>), asked of the
/// host once, and never answered from a parse of the text as written while the host's answer is outstanding.
/// </summary>
[TestClass]
public sealed class ParsingClientServiceLiveLinesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-ws");

    private const string Split = "Sub M()\r\n#If C Then\r\n    If a Then\r\n#Else\r\n    If b Then\r\n#End If\r\n    x = 1\r\n    End If\r\nEnd Sub\r\n";

    private const string Plain = "Sub M()\r\n#If C Then\r\n    x = 1\r\n#End If\r\nEnd Sub\r\n";

    private sealed class Rig
    {
        public IRDCoreClientApp Parser { get; } = Substitute.For<IRDCoreClientApp>();

        public IRDCoreClientApp Host { get; } = Substitute.For<IRDCoreClientApp>();

        public ParsingClientService Sut { get; }

        public Uri Uri { get; } = new("file:///c:/ws/src/Mod1.bas");

        public int ParseRequests { get; private set; }

        // what the host was asked, in order.
        public List<DeadBranchesParams> Asked { get; } = [];

        // the document is a module of the project the host runs, unless its projects or its being lone say otherwise.
        public Rig(string text, Func<ModuleParseResult, DeadBranchesResult?> answer, bool providesDefine = true, IReadOnlyList<string>? projects = null,
            bool lone = false, TimeSpan? hostWaitCap = null)
        {
            Parser.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs(call =>
            {
                ParseRequests++;
                var fragment = call.Arg<ParseDocumentParams>().Fragment;
                return PlatformJsonEnvelope.Of(new ModuleParser().Parse(Uri, fragment ?? string.Empty));
            });

            Host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = providesDefine ? [nameof(DefineSymbols)] : [] });
            Host.SendRequestAsync<DeadBranchesParams, DeadBranchesResult>(default!, default).ReturnsForAnyArgs(call =>
            {
                Asked.Add(call.Arg<DeadBranchesParams>());
                return answer(new ModuleParser().Parse(Uri, text))!;
            });

            var orchestration = Substitute.For<IPlatformOrchestrationService>();
            orchestration.ParsingService.Returns(Parser);
            orchestration.RuntimeEnvironment.Returns(Host);

            var documents = Substitute.For<IWorkspaceDocumentService>();
            var document = lone ? new WorkspaceDocument(Uri, text) : new WorkspaceDocument("Mod1.bas", Root, text) { Projects = projects ?? [Root] };
            documents.WorkspaceRoot.Returns(Root);
            documents.TryGetDocument(Uri, out Arg.Any<WorkspaceDocument>()).Returns(call =>
            {
                call[1] = document;
                return true;
            });
            Document = document;
            Sut = new ParsingClientService(orchestration, documents, NullLogger<ParsingClientService>.Instance)
            {
                HostRetryEvery = TimeSpan.FromMilliseconds(1), HostWaitCap = hostWaitCap ?? TimeSpan.FromMinutes(1),
            };
        }

        public WorkspaceDocument Document { get; }

        public int HostRequests => Host.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IRDCoreClientApp.SendRequestAsync));
    }

    // the host's answer: the body of the directive that has the line is dead.
    private static DeadBranchesResult Dead(ModuleParseResult parse, string line, string text = Split)
        => new() { Composed = true, DeadBranches = [.. RDCore.Tests.Symbols.TestDeadBranches.HoldingLine(parse, text, line)] };

    [TestMethod]
    public async Task AModuleWithNoDirective_IsParsedOnce_AndTheHostIsNotAsked()
    {
        var rig = new Rig("Sub M()\r\nEnd Sub\r\n", _ => throw new AssertFailedException("asked"));

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNull(parse.First);
        Assert.AreEqual(1, rig.ParseRequests);
    }

    [TestMethod]
    public async Task AModuleWithADirectiveThatNoBranchSplits_IsParsedOnce_AndTheHostIsAskedOnce()
    {
        var rig = new Rig(Plain, parse => Dead(parse, "x = 1", Plain));

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNull(parse.First);
        Assert.AreEqual(1, rig.ParseRequests);
        Assert.AreEqual(1, rig.HostRequests);
    }

    [TestMethod]
    public async Task AModuleWithASplitBlock_IsParsedTwice_AndTheChosenParseIsTheOneKept()
    {
        var rig = new Rig(Split, parse => Dead(parse, "If a Then"));

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.AreEqual(2, rig.ParseRequests);
        Assert.IsNotNull(parse.First);
        Assert.IsTrue(parse.IsSuccess);
        Assert.IsTrue(rig.Sut.TryGetCached(rig.Uri, out var cached));
        Assert.AreSame(parse, cached);
    }

    [TestMethod]
    public async Task TheSameVersionAskedAgain_IsParsedNoMore_AndTheHostIsAskedNoMore()
    {
        var rig = new Rig(Split, parse => Dead(parse, "If a Then"));
        var first = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        var again = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.AreSame(first, again);
        Assert.AreEqual(2, rig.ParseRequests);
        Assert.AreEqual(1, rig.HostRequests);
    }

    // the host answers with an error, or provides no capability: it has said nothing, and the text as written is the parse; nothing waits.
    [TestMethod]
    public async Task AnErrorAnswer_IsAbsent_AndTheParseIsTheTextAsWritten()
    {
        var rig = new Rig(Split, _ => null);

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNull(parse.First);
        Assert.AreEqual(1, rig.ParseRequests);
    }

    [TestMethod]
    public async Task AHostWithoutTheCapability_IsNotAsked()
    {
        var rig = new Rig(Split, _ => throw new AssertFailedException("asked"), providesDefine: false);

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNull(parse.First);
    }

    // CHOOSING: the host has composed no session: the parse is not answered, and nothing is cached, until it answers.
    [TestMethod]
    public async Task AHostThatHasComposedNoSession_IsWaitedFor_AndNothingIsCachedBeforeItAnswers()
    {
        var composed = false;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig(Split, parse =>
        {
            if (composed)
            {
                return Dead(parse, "If a Then");
            }

            asked.TrySetResult();
            return new DeadBranchesResult { Composed = false };
        });

        var pending = rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);
        await asked.Task.WaitAsync(TimeSpan.FromMinutes(1));

        Assert.IsFalse(pending.IsCompleted, "the choice is pending");
        Assert.IsFalse(rig.Sut.TryGetCached(rig.Uri, 0, out _), "the versioned read says it is not cached");
        Assert.IsFalse(rig.Sut.TryGetCached(rig.Uri, out _), "there is no settled parse of a first parse");

        composed = true;
        var parse = await pending.WaitAsync(TimeSpan.FromMinutes(1));

        Assert.IsNotNull(parse.First);
        // the sync that follows the awaited parse reads the chosen parse by the version it is of, and never the one as written.
        Assert.IsTrue(rig.Sut.TryGetCached(rig.Uri, rig.Document.Version, out var settled));
        Assert.AreSame(parse, settled);
    }

    // a host that never composes its session does not hang the read: after the cap the module is read as written, and the host was asked more than once.
    [TestMethod]
    public async Task AHostThatNeverComposesItsSession_IsWaitedForNoLongerThanTheCap_AndTheModuleIsReadAsWritten()
    {
        var rig = new Rig(Split, _ => new DeadBranchesResult { Composed = false }, hostWaitCap: TimeSpan.Zero);

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNull(parse.First);
        Assert.IsNotEmpty(rig.Asked);
        Assert.IsTrue(rig.Sut.TryGetCached(rig.Uri, rig.Document.Version, out _), "the parse as written is kept, so nothing is left undefined");
    }

    // method-not-found, or any failure of the request: "absent", as for a host that answers nothing.
    [TestMethod]
    public async Task ARequestThatFails_IsAbsent_AndTheModuleIsReadAsWritten()
    {
        var rig = new Rig(Split, _ => throw new InvalidOperationException("method not found"));

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNull(parse.First);
        Assert.HasCount(1, rig.Asked);
    }

    // the project the document is a module of is asked about, and the one the host runs is asked as none.
    [TestMethod]
    public async Task ADocumentOfTheProjectTheHostRuns_IsAskedWithNoRoot()
    {
        var rig = new Rig(Split, parse => Dead(parse, "If a Then"));

        _ = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNull(rig.Asked.Single().WorkspaceRoot);
    }

    // another project's constants are those of its analysis session, composed by the sync: asked with the project's root, and not waited for when it is not.
    [TestMethod]
    public async Task ADocumentOfAnotherProject_IsAskedWithThatProjectsRoot_AndIsNotWaitedFor()
    {
        var other = Path.Combine(Path.GetTempPath(), "rdcore-other-project");
        var rig = new Rig(Split, _ => new DeadBranchesResult { Composed = false }, projects: [other]);

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNull(parse.First);
        Assert.HasCount(1, rig.Asked, "not asked again while it waits: it does not wait");
        Assert.AreEqual(SymbolUri.Root(other), rig.Asked[0].WorkspaceRoot);
    }

    [TestMethod]
    public async Task ADocumentOfAnotherProject_ThatIsComposed_IsChosenFromItsAnswer()
    {
        var other = Path.Combine(Path.GetTempPath(), "rdcore-other-project");
        var rig = new Rig(Split, parse => Dead(parse, "If a Then"), projects: [other]);

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.IsNotNull(parse.First);
    }

    // a document that is a module of no project is a project of its own, addressed by its own root.
    [TestMethod]
    public async Task ALoneDocument_IsAskedWithItsOwnRoot_AndChosenFromTheAnswer()
    {
        var rig = new Rig(Split, parse => Dead(parse, "If a Then"), lone: true);

        var parse = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        Assert.AreEqual(rig.Document.ProjectRoot, rig.Asked.Single().WorkspaceRoot);
        Assert.IsNotNull(parse.First);
    }

    // a fragment the host defines is chosen as a document is.
    [TestMethod]
    public async Task AFragmentTheHostDefines_IsChosenAsADocumentIs_AndAFragmentParsedForTheEditorIsNot()
    {
        var rig = new Rig(Split, parse => Dead(parse, "If a Then"));

        var defined = await rig.Sut.ParseFragmentLiveAsync(rig.Uri, Split, CancellationToken.None);
        var edited = await rig.Sut.ParseFragmentAsync(rig.Uri, Split, CancellationToken.None);

        Assert.IsNotNull(defined.First);
        Assert.IsNull(edited.First);
    }

    // REDEFINING: the chosen parse is stored and its module not yet defined: a pull waits until it is, and a document with no split block is not waited for.
    [TestMethod]
    public async Task ASplitDocument_IsRedefining_UntilItsModuleIsDefined()
    {
        var rig = new Rig(Split, parse => Dead(parse, "If a Then"));
        _ = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        var waiting = rig.Sut.WhenRedefinedAsync(rig.Uri, CancellationToken.None);
        Assert.IsFalse(waiting.IsCompleted);

        rig.Sut.Redefined(rig.Uri);
        await waiting.WaitAsync(TimeSpan.FromMinutes(1));
        await rig.Sut.WhenRedefinedAsync(new Uri("file:///c:/ws/src/Other.bas"), CancellationToken.None);
    }

    [TestMethod]
    public async Task ARechoice_AsksTheHostAgain_AndKeepsTheParseItMakes()
    {
        var rig = new Rig(Split, parse => Dead(parse, "If a Then"));
        var chosen = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        await rig.Sut.RechooseAsync(CancellationToken.None);

        Assert.AreEqual(2, rig.HostRequests);
        Assert.IsTrue(rig.Sut.TryGetCached(rig.Uri, out var cached));
        Assert.AreEqual(chosen.SyntaxErrors.Length, cached.SyntaxErrors.Length);
        Assert.IsNotNull(cached.First);
    }

    // the arguments of the project changed: another branch is dead, and no block is split. The parse kept is another one, or whoever composes the workspace
    // from it keeps the values of the branch that was live.
    [TestMethod]
    public async Task ARechoice_ThatMakesAnotherBranchDead_KeepsAnotherParse_ThoughNoBlockIsSplit()
    {
        const string text = "#If C Then\r\nConst K = 11\r\n#Else\r\nConst K = 7\r\n#End If\r\n";
        var line = "K = 11";
        var rig = new Rig(text, parse => Dead(parse, line, text));
        var before = await rig.Sut.ParseDocumentAsync(rig.Uri, CancellationToken.None);

        line = "K = 7";
        await rig.Sut.RechooseAsync(CancellationToken.None);

        Assert.IsTrue(rig.Sut.TryGetCached(rig.Uri, out var after));
        Assert.AreNotSame(before, after);
        Assert.AreEqual(1, before.DeadBranches.Single().Range.Start.Line);
        Assert.AreEqual(3, after.DeadBranches.Single().Range.Start.Line);
    }
}
