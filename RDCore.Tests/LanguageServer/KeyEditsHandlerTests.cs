using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.LanguageServer.Formatting;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using System.IO.Pipelines;
using OmniSharpLanguageServer = OmniSharp.Extensions.LanguageServer.Server.LanguageServer;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <c>rdcore/textDocument/keyEdits</c>: what a key changes beside its own effect in a document the server holds, by the settings as they are when the request
/// is made, and with no parse.
/// </summary>
[TestClass]
public sealed class KeyEditsHandlerTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-key-edits-ws");

    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly SdkAppOptions _options = new();
    private readonly IncomingDocumentChanges _incoming = new();

    private KeyEditsHandler Sut() => new(new CodeFormattingService(_documents, _parsing, Options.Create(_options)), _incoming);

    private Uri Holds(string text, string name = "Module1.bas")
    {
        var document = new WorkspaceDocument(name, Root, text);
        var uri = document.Id.Uri.ToUri();
        _documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        return uri;
    }

    private static KeyEditsRequest Request(Uri? document, KeyEditsKind kind, int start, int end, string? deleted = null) => new()
    {
        TextDocument = document is null ? null : new KeyEditsDocument { Uri = document },
        Range = new SourceRange(0, start, 0, end),
        Kind = kind,
        Deleted = deleted,
    };

    private static string Shown(IReadOnlyList<RefactorTextEdit>? edits)
        => edits is null ? "null" : string.Join(", ", edits.Select(edit => $"{edit.Range.Start.Character}-{edit.Range.End.Character} '{edit.NewText}'"));

    [TestMethod]
    [DataRow("x = 2 + 2)", KeyEditsKind.DeletedOpener, 4, 4, "(", "9-10 ''")]
    [DataRow("x = \"ab\"", KeyEditsKind.BreakString, 6, 6, null, "6-6 '\" & vbNewLine & _\r\n    \"'")]
    [DataRow("x = \"a \"b\"\"", KeyEditsKind.Wrapped, 5, 10, null, "7-7 '\"', 9-9 '\"'")]
    [DataRow("x = 2 + 2", KeyEditsKind.DeletedOpener, 4, 4, "(", "null")]
    public async Task AKey_IsAnsweredTheEditsItLeavesToDo_WithNoParse(string text, KeyEditsKind kind, int start, int end, string? deleted, string expected)
    {
        var uri = Holds(text);

        Assert.AreEqual(expected, Shown(await Sut().Handle(Request(uri, kind, start, end, deleted), CancellationToken.None)));
        await _parsing.DidNotReceiveWithAnyArgs().ParseDocumentAsync(default!, default);
    }

    [TestMethod]
    public async Task TheSetting_IsTheOneThereIsWhenTheRequestIsMade()
    {
        var uri = Holds("x = \"ab\"");
        var handler = Sut();
        Assert.IsNotNull(await handler.Handle(Request(uri, KeyEditsKind.BreakString, 6, 6), CancellationToken.None));

        _options.Formatting.SplitStrings = false;

        Assert.IsNull(await handler.Handle(Request(uri, KeyEditsKind.BreakString, 6, 6), CancellationToken.None));
    }

    [TestMethod]
    public async Task ADocumentThatIsNoModuleTheServerHolds_IsAnsweredNull()
    {
        var program = Holds("10 x = \"ab\"", "Program1.rdc");

        Assert.IsNull(await Sut().Handle(Request(program, KeyEditsKind.BreakString, 9, 9), CancellationToken.None), "a program");
        Assert.IsNull(await Sut().Handle(Request(new Uri(Path.Combine(Root, "Nope.bas")), KeyEditsKind.BreakString, 6, 6), CancellationToken.None), "not held");
        Assert.IsNull(await Sut().Handle(Request(null, KeyEditsKind.BreakString, 6, 6), CancellationToken.None), "no document");
    }

    // the range is of the text the change made, which the server does not have yet.
    [TestMethod]
    public async Task AChangeThatIsNotAppliedYet_EndsTheRequest_ContentModified()
    {
        var uri = Holds("x = \"ab\"");
        _incoming.Arrived(uri);

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => Sut().Handle(Request(uri, KeyEditsKind.BreakString, 6, 6), CancellationToken.None));

        Assert.AreEqual(IncomingDocumentChanges.ContentModified().Code, refused.Code);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AClient_IsAnsweredOverTheWire_ForEachKind_AndNullWhenThereIsNothing()
    {
        var uri = Holds("x = \"a \"b\"\"");
        using var timeout = new CancellationTokenSource(SafetyCap);
        var toServer = new Pipe();
        var toClient = new Pipe();
        var serving = OmniSharpLanguageServer.From(server => server.WithInput(toServer.Reader).WithOutput(toClient.Writer).AddHandler(Sut()), timeout.Token);
        var connecting = LanguageClient.From(client => client.WithInput(toClient.Reader).WithOutput(toServer.Writer), timeout.Token);
        await Task.WhenAll(serving, connecting);
        using var server = await serving;
        using var client = await connecting;
        async Task<string> Asked(KeyEditsRequest request) => Shown(await client.SendRequest<IReadOnlyList<RefactorTextEdit>?>(request, timeout.Token));

        Assert.AreEqual("7-7 '\"', 9-9 '\"'", await Asked(Request(uri, KeyEditsKind.Wrapped, 5, 10)));
        Assert.AreEqual("6-6 '\" & vbNewLine & _\r\n    \"'", await Asked(Request(uri, KeyEditsKind.BreakString, 6, 6)));
        Assert.AreEqual("null", await Asked(Request(uri, KeyEditsKind.DeletedOpener, 0, 0, "(")));
    }
}
