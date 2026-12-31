using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Tests.LanguageServer;

[TestClass]
public sealed class ParsingClientServiceTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-ws");

    private static PlatformJsonEnvelope SampleEnvelope
        => PlatformJsonEnvelope.Of(new ModuleParser().Parse(TestUri.TestModuleUri(), "Public Sub Foo()\r\nEnd Sub"));

    private static (ParsingClientService Sut, IRDCoreClientApp Parser, IWorkspaceDocumentService Documents) Build()
    {
        var parser = Substitute.For<IRDCoreClientApp>();
        parser.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs(SampleEnvelope);

        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.ParsingService.Returns(parser);

        var documents = Substitute.For<IWorkspaceDocumentService>();

        return (new ParsingClientService(orchestration, documents, NullLogger<ParsingClientService>.Instance), parser, documents);
    }

    // NSubstitute's out-parameter support: the callback writes the out value via the call's argument index.
    private static void StubDocument(IWorkspaceDocumentService documents, Uri uri, WorkspaceDocument document)
        => documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>())
            .Returns(call => { call[1] = document; return true; });

    [TestMethod]
    public async Task ParseDocumentAsync_WaitsForReady_SendsRequest_AndCaches()
    {
        var (sut, parser, documents) = Build();
        var uri = new Uri("file:///c:/ws/src/Mod1.bas");
        var document = new WorkspaceDocument("Mod1.bas", Root, "Public Sub Foo()\r\nEnd Sub");
        StubDocument(documents, uri, document);

        var result = await sut.ParseDocumentAsync(uri, CancellationToken.None);

        await parser.Received(1).WaitForReadyAsync(Arg.Any<CancellationToken>());
        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            Arg.Is<ParseDocumentParams>(p => p.DocumentUri == uri && p.Fragment == document.Text),
            Arg.Any<CancellationToken>());

        Assert.IsTrue(result.IsSuccess);
        Assert.IsTrue(sut.TryGetCached(uri, out var cached));
        Assert.AreSame(result, cached);
    }

    // the parser is told the language the client opened the document in, which is the language of a document that is the source file of none (an
    // untitled: buffer): in a parse of the document, and of a fragment of it.
    [TestMethod]
    public async Task TheParser_IsToldTheLanguageTheClientOpenedTheDocumentIn()
    {
        var (sut, parser, documents) = Build();
        var uri = new Uri("untitled:Untitled-1");
        StubDocument(documents, uri, new WorkspaceDocument(uri, "x = 1") { LanguageId = "vbscript" });

        await sut.ParseDocumentAsync(uri, CancellationToken.None);
        await sut.ParseFragmentAsync(uri, "x = 2", CancellationToken.None);

        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            Arg.Is<ParseDocumentParams>(p => p.DocumentUri == uri && p.Fragment == "x = 1" && p.LanguageId == "vbscript"), Arg.Any<CancellationToken>());
        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            Arg.Is<ParseDocumentParams>(p => p.DocumentUri == uri && p.Fragment == "x = 2" && p.LanguageId == "vbscript"), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ParseDocumentAsync_OfAModuleThatIsNoForm_KeepsTheJsonTheParserAnswered()
    {
        var (sut, parser, documents) = Build();
        // told apart from what writing the same parse again gives by the space it starts with, which a reader skips.
        var answered = new PlatformJsonEnvelope { Json = " " + SampleEnvelope.Json };
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs(answered);
        var uri = new Uri("file:///c:/ws/src/Mod1.bas");
        StubDocument(documents, uri, new WorkspaceDocument("Mod1.bas", Root, "Public Sub Foo()\r\nEnd Sub"));

        var result = await sut.ParseDocumentAsync(uri, CancellationToken.None);

        Assert.AreEqual(answered.Json, ParserJson.Of(result));
    }

    [TestMethod]
    public async Task ParseDocumentAsync_NoWorkspaceDocumentLoaded_FailsWithoutContactingTheParser()
    {
        var (sut, parser, _) = Build();
        var uri = new Uri("file:///c:/ws/src/Ghost.bas");

        var result = await sut.ParseDocumentAsync(uri, CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsTrue(sut.TryGetCached(uri, out var cached));
        Assert.AreSame(result, cached);
        await parser.DidNotReceive().WaitForReadyAsync(Arg.Any<CancellationToken>());
        await parser.DidNotReceive().SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ParseWorkspaceAsync_ParsesEachDocument()
    {
        var (sut, parser, documents) = Build();
        var module = new WorkspaceDocument("src/Mod1.bas", Root, "x");
        var klass = new WorkspaceDocument("src/Cls1.cls", Root, "y");
        documents.GetAllDocuments().Returns([module, klass]);
        StubDocument(documents, module.Id.Uri.ToUri(), module);
        StubDocument(documents, klass.Id.Uri.ToUri(), klass);

        await sut.ParseWorkspaceAsync(CancellationToken.None);

        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            Arg.Is<ParseDocumentParams>(p => p.DocumentUri == module.Id.Uri.ToUri() && p.Fragment == module.Text),
            Arg.Any<CancellationToken>());
        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            Arg.Is<ParseDocumentParams>(p => p.DocumentUri == klass.Id.Uri.ToUri() && p.Fragment == klass.Text),
            Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public void ModuleTypeOf_ReadsTheVersionHeader_NotTheExtension()
    {
        // the header, not the .cls/.bas extension, is the signal (RDCore.SDK.Workspace.ModuleHeader).
        var classWithoutClsExtension = new WorkspaceDocument(
            "src/Weird.txt", Root, "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"Weird\"\r\n");
        var standardWithClsExtension = new WorkspaceDocument(
            "src/NotReally.cls", Root, "Attribute VB_Name = \"NotReally\"\r\n");

        Assert.AreEqual(ModuleType.ClassModule, ParsingClientService.ModuleTypeOf(classWithoutClsExtension));
        Assert.AreEqual(ModuleType.StdModule, ParsingClientService.ModuleTypeOf(standardWithClsExtension));
    }

    // a form ported to RDForms: its .rdform has no VERSION header, and its controls are in the .xaml beside it, the document's companion.
    private const string PortedCode = "Attribute VB_Name = \"Form1\"\r\nAttribute VB_PredeclaredId = True\r\nOption Explicit\r\n";

    private const string PortedDocument =
        "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Ported\">\n" +
        "  <TextBox Name=\"Text1\" Text=\"Text1\" TabIndex=\"0\" />\n" +
        "</Form>\n";

    [TestMethod]
    public void ModuleTypeOf_APortedForm_IsAClassModule_ByItsRDFormExtension()
        => Assert.AreEqual(ModuleType.ClassModule, ParsingClientService.ModuleTypeOf(new WorkspaceDocument("Forms/Form1.rdform", Root, PortedCode)));

    [TestMethod]
    public async Task ParseDocumentAsync_OfAPortedForm_SetsTheFormItsDocumentDeclares()
    {
        FormDesigner.Register(RDCore.Forms.Xaml.FormXamlDocumentReader.Instance);
        var (sut, _, documents) = Build();
        var uri = new Uri("file:///c:/ws/Forms/Form1.rdform");
        StubDocument(documents, uri, new WorkspaceDocument("Forms/Form1.rdform", Root, PortedCode) { Companion = System.Text.Encoding.UTF8.GetBytes(PortedDocument) });

        var designer = (await sut.ParseDocumentAsync(uri, CancellationToken.None)).Designer;

        Assert.AreEqual(FormDesignerKind.RDForms, designer?.Kind);
        Assert.AreEqual("Text1", designer!.DeclaredControls().Single().Name);
    }

    [TestMethod]
    public async Task ParseDocumentAsync_OfAUserFormWithoutItsFrx_SetsTheFormItsTextDeclares_WithNoControls()
    {
        var (sut, _, documents) = Build();
        var uri = new Uri("file:///c:/ws/Forms/Form1.frm");
        StubDocument(documents, uri, new WorkspaceDocument(
            "Forms/Form1.frm", Root,
            "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 \r\n   Caption         =   \"Form1\"\r\n   OleObjectBlob   =   \"Form1.frx\":0000\r\nEnd\r\n" +
            "Attribute VB_Name = \"Form1\"\r\nOption Explicit\r\n"));

        var designer = (await sut.ParseDocumentAsync(uri, CancellationToken.None)).Designer;

        Assert.AreEqual(FormDesignerKind.MSForms, designer?.Kind);
        Assert.IsTrue(designer!.IsMissingState);
        Assert.AreEqual("Form1", designer.Caption);
        Assert.AreEqual(0, designer.AllControls().Count());
    }

    [TestMethod]
    public async Task ParseWorkspaceAsync_DoesNotThrow_WhenAParseRequestFails()
    {
        var (sut, parser, documents) = Build();
        var module = new WorkspaceDocument("src/Mod1.bas", Root, "x");
        documents.GetAllDocuments().Returns([module]);
        StubDocument(documents, module.Id.Uri.ToUri(), module);
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default)
            .ThrowsForAnyArgs(new InvalidOperationException("boom"));

        await sut.ParseWorkspaceAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task ParseDocumentAsync_NullEnvelope_CachesAFailedResult()
    {
        var (sut, parser, documents) = Build();
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs((PlatformJsonEnvelope)null!);
        var uri = new Uri("file:///c:/ws/src/Mod1.bas");
        StubDocument(documents, uri, new WorkspaceDocument("Mod1.bas", Root, "x"));

        var result = await sut.ParseDocumentAsync(uri, CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsTrue(sut.TryGetCached(uri, out var cached));
        Assert.AreSame(result, cached);
    }

    // ---- a parse is of one version of the text ----

    private static readonly Uri Mod1 = new("file:///c:/ws/src/Mod1.bas");

    [TestMethod]
    public async Task ParseDocumentAsync_OfTheSameVersion_IsNotParsedAgain()
    {
        var (sut, parser, documents) = Build();
        StubDocument(documents, Mod1, new WorkspaceDocument("Mod1.bas", Root, "x", version: 3));

        var first = await sut.ParseDocumentAsync(Mod1, CancellationToken.None);
        var second = await sut.ParseDocumentAsync(Mod1, CancellationToken.None);

        Assert.AreSame(first, second);
        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ParseDocumentAsync_OfALaterVersion_IsParsedAgain()
    {
        var (sut, parser, documents) = Build();
        StubDocument(documents, Mod1, new WorkspaceDocument("Mod1.bas", Root, "x", version: 3));
        await sut.ParseDocumentAsync(Mod1, CancellationToken.None);
        StubDocument(documents, Mod1, new WorkspaceDocument("Mod1.bas", Root, "x y", version: 4));

        await sut.ParseDocumentAsync(Mod1, CancellationToken.None);

        await parser.Received(2).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
        Assert.IsTrue(sut.TryGetCached(Mod1, 4, out _));
        Assert.IsFalse(sut.TryGetCached(Mod1, 3, out _), "the parse of text that is not there any more is not the parse of anything");
    }

    [TestMethod]
    public async Task AFailureToParse_IsNotTakenForTheParseOfTheVersion_SoTheNextAskIsAnotherTry()
    {
        var (sut, parser, documents) = Build();
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs((PlatformJsonEnvelope)null!);
        StubDocument(documents, Mod1, new WorkspaceDocument("Mod1.bas", Root, "x", version: 3));

        await sut.ParseDocumentAsync(Mod1, CancellationToken.None);
        await sut.ParseDocumentAsync(Mod1, CancellationToken.None);

        Assert.IsFalse(sut.TryGetCached(Mod1, 3, out _));
        await parser.Received(2).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AnInvalidatedParse_IsParsedAgainWhateverTheVersion()
    {
        var (sut, parser, documents) = Build();
        StubDocument(documents, Mod1, new WorkspaceDocument("Mod1.bas", Root, "x", version: 3));
        await sut.ParseDocumentAsync(Mod1, CancellationToken.None);

        sut.Invalidate(Mod1);
        await sut.ParseDocumentAsync(Mod1, CancellationToken.None);

        Assert.IsTrue(sut.TryGetCached(Mod1, 3, out _));
        await parser.Received(2).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
    }

    // the workspace is defined with the last parse there is of each module: one that is being parsed again, as the client has just opened it, is not left out.
    [TestMethod]
    public async Task AnInvalidatedParse_IsTheLastOneThereIs_UntilTheDocumentIsParsedAgain()
    {
        var (sut, _, documents) = Build();
        StubDocument(documents, Mod1, new WorkspaceDocument("Mod1.bas", Root, "x", version: 3));
        var parsed = await sut.ParseDocumentAsync(Mod1, CancellationToken.None);

        sut.Invalidate(Mod1);

        Assert.IsFalse(sut.TryGetCached(Mod1, 3, out _), "it is the parse of no version");
        Assert.IsTrue(sut.TryGetCached(Mod1, out var last));
        Assert.AreSame(parsed, last);
        var again = await sut.ParseDocumentAsync(Mod1, CancellationToken.None);
        Assert.IsTrue(sut.TryGetCached(Mod1, out last));
        Assert.AreSame(again, last);
    }

    [TestMethod]
    public async Task AnInvalidatedParse_OfADocumentThatIsGone_IsForgotten()
    {
        var (sut, _, documents) = Build();
        StubDocument(documents, Mod1, new WorkspaceDocument("Mod1.bas", Root, "x", version: 3));
        await sut.ParseDocumentAsync(Mod1, CancellationToken.None);
        documents.TryGetDocument(Mod1, out Arg.Any<WorkspaceDocument>()).Returns(false);

        sut.Invalidate(Mod1);

        Assert.IsFalse(sut.TryGetCached(Mod1, out _));
    }

    [TestMethod]
    public async Task AProgramOfTheBasic_IsParsedAsTheModuleItIs()
    {
        var (sut, parser, documents) = Build();
        var uri = new Uri("file:///c:/ws/src/hello.rdc");
        StubDocument(documents, uri, new WorkspaceDocument("hello.rdc", Root, "100 X = 1\r\n"));

        await sut.ParseDocumentAsync(uri, CancellationToken.None);

        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            Arg.Is<ParseDocumentParams>(p => p.Fragment == "Public Sub Main()\r\n100 X = 1\r\nEnd Sub\r\n"), Arg.Any<CancellationToken>());
    }
    [TestMethod]
    public void ParseDocumentParams_CarriesTheMethodAttribute()
    {
        var method = typeof(ParseDocumentParams)
            .GetCustomAttributes(typeof(OmniSharp.Extensions.JsonRpc.MethodAttribute), false)
            .Cast<OmniSharp.Extensions.JsonRpc.MethodAttribute>()
            .SingleOrDefault();

        Assert.IsNotNull(method, "ParseDocumentParams needs [Method] so the JSON-RPC layer can infer the request method by type.");
        Assert.AreEqual(RDCoreComponentProtocol.ParseFullDocument, method.Method);
    }

    [TestMethod]
    public async Task AFragmentParsedAgain_IsTheParseItWas_WithoutAskingTheParser()
    {
        var (sut, parser, _) = Build();
        var uri = TestUri.TestModuleUri();

        var first = await sut.ParseFragmentAsync(uri, "Public Sub A()\r\nEnd Sub", CancellationToken.None);
        var again = await sut.ParseFragmentAsync(uri, "Public Sub A()\r\nEnd Sub", CancellationToken.None);
        var other = await sut.ParseFragmentAsync(uri, "Public Sub B()\r\nEnd Sub", CancellationToken.None);

        Assert.AreSame(first, again, "the very same parse: what is composed of it is reused too");
        Assert.AreNotSame(first, other);
        await parser.Received(2).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task OnlyTheLastFewFragments_AreKept()
    {
        var (sut, parser, _) = Build();
        var uri = TestUri.TestModuleUri();

        foreach (var name in new[] { "A", "B", "C", "D", "E", "A" })
        {
            await sut.ParseFragmentAsync(uri, $"Public Sub {name}()\r\nEnd Sub", CancellationToken.None);
        }

        await parser.Received(6).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public void PlatformJsonEnvelope_RoundTripsAPolymorphicParseResult()
    {
        var original = new ModuleParser().Parse(TestUri.TestModuleUri(),
            "Public Function Add(ByVal a As Long) As Long\r\nEnd Function");

        var result = PlatformJsonEnvelope.Of(original).Unwrap<ModuleParseResult>();

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(original.SyntaxTree!.Children.Length, result.SyntaxTree!.Children.Length);
    }

    // a parser whose answers are held until the test gives them, with the token each request was sent with.
    private static HeldRequests HeldAnswers(IRDCoreClientApp parser)
    {
        var requests = new HeldRequests();
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs(call => requests.Add(call.ArgAt<CancellationToken>(1)));
        return requests;
    }

    // the cap only keeps a request that never comes from hanging the run: the wait ends when the fake parser is asked.
    private static async Task WhenAsked(HeldRequests requests, int count)
        => await requests.Asked(count).WaitAsync(SafetyCap);

    // the requests the fake parser was sent, in the order it was sent them, each completing the signal of its number.
    private sealed class HeldRequests
    {
        private readonly List<(TaskCompletionSource<PlatformJsonEnvelope> Answer, CancellationToken Token)> _requests = [];
        private readonly List<TaskCompletionSource> _asked = [];

        public (TaskCompletionSource<PlatformJsonEnvelope> Answer, CancellationToken Token) this[int index]
        {
            get
            {
                lock (_requests)
                {
                    return _requests[index];
                }
            }
        }

        public Task<PlatformJsonEnvelope> Add(CancellationToken token)
        {
            var answer = new TaskCompletionSource<PlatformJsonEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource asked;
            lock (_requests)
            {
                _requests.Add((answer, token));
                asked = SignalOf(_requests.Count);
            }

            asked.TrySetResult();
            return answer.Task;
        }

        // completed once the parser has been sent count requests.
        public Task Asked(int count)
        {
            lock (_requests)
            {
                return SignalOf(count).Task;
            }
        }

        private TaskCompletionSource SignalOf(int count)
        {
            while (_asked.Count < count)
            {
                _asked.Add(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            return _asked[count - 1];
        }
    }

    // the parser handles one request at a time: the next document is asked for while the first is parsed, and no more than that one.
    [TestMethod]
    public async Task ParseWorkspaceAsync_HasTwoParsesInFlight_AndAsksForTheThirdOnceTheFirstIsAnswered()
    {
        var (sut, parser, documents) = Build();
        var requests = HeldAnswers(parser);
        WorkspaceDocument[] modules = [new("src/Mod1.bas", Root, "x"), new("src/Mod2.bas", Root, "y"), new("src/Mod3.bas", Root, "z")];
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        documents.GetAllDocuments().Returns(modules);
        foreach (var module in modules)
        {
            documents.TryGetDocument(module.Id.Uri.ToUri(), out Arg.Any<WorkspaceDocument>())
                .Returns(call => { asked.Enqueue(module.Name); call[1] = module; return true; });
        }

        // a document is looked up as its parse is asked for, before the call returns.
        var loading = sut.ParseWorkspaceAsync(CancellationToken.None);
        var whileTheFirstIsParsed = asked.Distinct().ToArray();

        CollectionAssert.AreEqual(new[] { "Mod1", "Mod2" }, whileTheFirstIsParsed);
        await WhenAsked(requests, 2);
        requests[0].Answer.SetResult(SampleEnvelope);
        requests[1].Answer.SetResult(SampleEnvelope);
        await WhenAsked(requests, 3);
        requests[2].Answer.SetResult(SampleEnvelope);
        await loading.WaitAsync(SafetyCap);

        CollectionAssert.AreEqual(new[] { "Mod1", "Mod2", "Mod3" }, asked.Distinct().ToArray());
    }

    // a parse that was asked for ahead and fails is the failure of its own document alone: the fourth is not asked for before it fails, and still is after.
    [TestMethod]
    public async Task ParseWorkspaceAsync_ParsesTheOtherDocuments_WhenTheParseAskedForAheadFails()
    {
        var (sut, parser, documents) = Build();
        WorkspaceDocument[] modules =
            [new("src/Mod1.bas", Root, "x"), new("src/Mod2.bas", Root, "y"), new("src/Mod3.bas", Root, "z"), new("src/Mod4.bas", Root, "w")];
        documents.GetAllDocuments().Returns(modules);
        foreach (var module in modules)
        {
            StubDocument(documents, module.Id.Uri.ToUri(), module);
        }

        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default).ReturnsForAnyArgs(call =>
            call.ArgAt<ParseDocumentParams>(0).Fragment == "y"
                ? Task.FromException<PlatformJsonEnvelope>(new InvalidOperationException("boom"))
                : Task.FromResult(SampleEnvelope));

        await sut.ParseWorkspaceAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { true, false, true, true }, modules.Select(module => sut.TryGetCached(module.Id.Uri.ToUri(), out _)).ToArray());
    }

    [TestMethod]
    public async Task ParseDocumentAsync_OfAVersionAlreadyBeingParsed_WaitsForThatParse_AndAsksNoOther()
    {
        var (sut, parser, documents) = Build();
        var requests = HeldAnswers(parser);
        var uri = new Uri("file:///c:/ws/src/Mod1.bas");
        StubDocument(documents, uri, new WorkspaceDocument("Mod1.bas", Root, "Public Sub Foo()\r\nEnd Sub"));

        var first = sut.ParseDocumentAsync(uri, CancellationToken.None);
        var second = sut.ParseDocumentAsync(uri, CancellationToken.None);
        await WhenAsked(requests, 1);
        requests[0].Answer.SetResult(SampleEnvelope);

        // one tree, and so one set of node identities: the ones the host is defined from, whichever caller asked first.
        Assert.AreSame(await first, await second);
        Assert.AreSame((await first).SyntaxTree, (await second).SyntaxTree);
        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ParseDocumentAsync_OfADocumentOpenedWithTheVersionItWasReadFromDiskWith_ParsesTheClientsText()
    {
        // the client opens a document with its own text - a buffer it restored - and the version the workspace read it from disk with, while the disk text's
        // parse is still out: what is parsed and kept for that version is the client's text.
        var (sut, parser, documents) = Build();
        var requests = HeldAnswers(parser);
        var uri = new Uri("file:///c:/ws/src/Mod1.bas");
        StubDocument(documents, uri, new WorkspaceDocument("Mod1.bas", Root, "Public Sub Disk()\r\nEnd Sub"));

        var fromDisk = sut.ParseDocumentAsync(uri, CancellationToken.None);
        await WhenAsked(requests, 1);
        StubDocument(documents, uri, new WorkspaceDocument("Mod1.bas", Root, "Public Sub Client()\r\nEnd Sub"));
        sut.Invalidate(uri);
        var opened = sut.ParseDocumentAsync(uri, CancellationToken.None);
        await WhenAsked(requests, 2);

        Assert.IsTrue(requests[0].Token.IsCancellationRequested, "the disk text's parse was told to stop");
        requests[0].Answer.TrySetCanceled(requests[0].Token);
        requests[1].Answer.SetResult(SampleEnvelope);
        Assert.AreSame(await opened, await fromDisk, "the caller of the disk text's parse is given the parse of the text the document reads now");
        await parser.Received(1).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            Arg.Is<ParseDocumentParams>(request => request.Fragment!.Contains("Client")), Arg.Any<CancellationToken>());
        Assert.IsTrue(sut.TryGetCached(uri, 1, out var kept));
        Assert.AreSame(await opened, kept);
    }

    [TestMethod]
    public async Task ParseDocumentAsync_OfAFormWhoseDocumentIsAnotherMeanwhile_IsGivenTheControlsItDeclaresNow()
    {
        FormDesigner.Register(RDCore.Forms.Xaml.FormXamlDocumentReader.Instance);
        var (sut, parser, documents) = Build();
        var asked = new TaskCompletionSource();
        var first = new TaskCompletionSource<PlatformJsonEnvelope>();
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(default!, default)
            .ReturnsForAnyArgs(_ => asked.TrySetResult() ? first.Task : Task.FromResult(SampleEnvelope));
        var uri = new Uri("file:///c:/ws/Forms/Form1.rdform");
        WorkspaceDocument Declaring(string control) => new("Forms/Form1.rdform", Root, PortedCode)
        {
            Companion = System.Text.Encoding.UTF8.GetBytes(PortedDocument.Replace("Text1", control)),
        };
        StubDocument(documents, uri, Declaring("Before"));

        var before = sut.ParseDocumentAsync(uri, CancellationToken.None);
        await asked.Task.WaitAsync(SafetyCap);
        StubDocument(documents, uri, Declaring("After"));
        var after = sut.ParseDocumentAsync(uri, CancellationToken.None);
        first.SetResult(SampleEnvelope);

        Assert.AreEqual("After", (await after).Designer!.DeclaredControls().Single().Name);
        Assert.AreEqual("After", (await before).Designer!.DeclaredControls().Single().Name);
    }

    [TestMethod]
    public async Task ParseDocumentAsync_OfALaterVersion_TellsTheParserToStopTheEarlierOne_WhoseCallerIsGivenTheLaterParse()
    {
        var (sut, parser, documents) = Build();
        var requests = HeldAnswers(parser);
        var uri = new Uri("file:///c:/ws/src/Mod1.bas");
        var document = new WorkspaceDocument("Mod1.bas", Root, "Public Sub Foo()\r\nEnd Sub");
        StubDocument(documents, uri, document);

        var earlier = sut.ParseDocumentAsync(uri, CancellationToken.None);
        await WhenAsked(requests, 1);
        StubDocument(documents, uri, document.WithText("Public Sub Foo()\r\n    Debug.Print 1\r\nEnd Sub"));
        var later = sut.ParseDocumentAsync(uri, CancellationToken.None);
        await WhenAsked(requests, 2);

        Assert.IsTrue(requests[0].Token.IsCancellationRequested, "the earlier parse was told to stop");
        Assert.IsFalse(requests[1].Token.IsCancellationRequested);
        requests[0].Answer.SetCanceled(requests[0].Token);
        requests[1].Answer.SetResult(SampleEnvelope);
        Assert.IsTrue((await later).IsSuccess);

        // a superseded parse is no failure of its caller's: it is given the parse of what the document reads now, which it joins.
        Assert.AreSame(await later, await earlier);
        await parser.Received(2).SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ParseDocumentAsync_ThatEveryCallerGaveUpOn_TellsTheParserToStop()
    {
        var (sut, parser, documents) = Build();
        var requests = HeldAnswers(parser);
        var uri = new Uri("file:///c:/ws/src/Mod1.bas");
        StubDocument(documents, uri, new WorkspaceDocument("Mod1.bas", Root, "Public Sub Foo()\r\nEnd Sub"));
        using var caller = new CancellationTokenSource();

        var parse = sut.ParseDocumentAsync(uri, caller.Token);
        await WhenAsked(requests, 1);
        await caller.CancelAsync();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => parse);
        Assert.IsTrue(requests[0].Token.IsCancellationRequested);
    }
}
