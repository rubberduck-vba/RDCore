using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Server;
using OmniSharpLanguageServer = OmniSharp.Extensions.LanguageServer.Server.LanguageServer;
using RDCore.LanguageServer.Formatting;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Formatting;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.Tests.Runtime.Libraries;
using System.IO.Pipelines;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// What VS Code answers for the section the language server asks for (<c>rdcore</c>): only what its user set, each key in camel case, objects nested, a list as
/// an array (RDCore.VSCode's settings middleware). The language server reads it as the settings it has, and serves with them: a hint turned off is not
/// answered, a document is indented as set, the diagnostics turned off are the server's list; what is VS Code's own in the section is none of the server's
/// settings.
/// </summary>
[TestClass]
public sealed class EditorSettingsAnswerTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine gives as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-editor-settings-ws");

    // the settings a language server has once its client answered the section with the answer given, as the SDK's ClientConfigurationFollower applies
    // them: what the client said, read from the server's configuration, on settings that are the server's own.
    private static async Task<SdkAppOptions> AnsweredAsync(string answer)
    {
        var options = new SdkAppOptions();
        var schema = SettingsSchema.Platform;
        var live = new LiveSettings([new LiveSettingsTarget(schema, string.Empty, options)], schema,
            Path.Combine(Path.GetTempPath(), "rdcore-nowhere", UserSettingsStore.FileName));
        using var timeout = new CancellationTokenSource(SafetyCap);
        var toServer = new Pipe();
        var toClient = new Pipe();
        var serving = OmniSharpLanguageServer.From(server => server
            .WithInput(toServer.Reader)
            .WithOutput(toClient.Writer)
            .WithConfigurationSection(LiveSettingsProtocol.Section), timeout.Token);
        var connecting = LanguageClient.From(client =>
        {
            client
                .WithInput(toClient.Reader)
                .WithOutput(toServer.Writer)
                .WithClientCapabilities(new ClientCapabilities
                {
                    Workspace = new WorkspaceClientCapabilities { Configuration = true, DidChangeConfiguration = new DidChangeConfigurationCapability() },
                });
            OmniSharp.Extensions.LanguageServer.Protocol.Workspace.ConfigurationExtensions.OnConfiguration(client, (request, _) =>
                Task.FromResult(new Container<JToken>(request.Items.Select(item
                    => item.Section == LiveSettingsProtocol.Section ? JToken.Parse(answer) : JValue.CreateNull()))));
        }, timeout.Token);

        await Task.WhenAll(serving, connecting).WaitAsync(SafetyCap);
        using var server = await serving;
        using var languageClient = await connecting;

        live.Apply(await SaidAsync(server));
        return options;
    }

    // what the client said, once the server has it: every answer here sets something, so a server that read nothing has not been answered yet.
    private static async Task<IReadOnlyDictionary<string, string>> SaidAsync(ILanguageServer server)
    {
        while (true)
        {
            var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = server.Configuration.GetReloadToken().RegisterChangeCallback(_ => reloaded.TrySetResult(), null);
            var said = LiveSettingsProtocol.Read(server.Configuration);
            if (said.Count > 0)
            {
                return said;
            }

            await reloaded.Task.WaitAsync(SafetyCap);
        }
    }

    private static async Task<InlayHint[]> HintsAsync(SdkAppOptions settings, string program)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        documents.WorkspaceRoot.Returns(Root);
        var document = new WorkspaceDocument("Main.rdc", Root, program, version: 1);
        documents.GetAllDocuments().Returns([document]);
        var uri = document.Id.Uri.ToUri();
        parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ModuleParser().Parse(uri, ParsingClientService.ModuleSourceOf(document))));
        var libraries = Substitute.For<IReferencedLibraryService>();
        libraries.SymbolsUnder(Arg.Any<Uri>()).Returns(call
            => [.. new LibrarySymbolProvider(call.Arg<Uri>(), ReferencedLibraries.Load(new InMemoryLibrarySource(), [], [StandardLibrary.LibraryName]), true)
                .ProvideSymbols()]);
        settings.Workspace = new SdkWorkspaceOptions { WorkspaceUri = Root, Language = "vba" };
        var options = Options.Create(settings);
        var handler = new InlayHintHandler(new RenameService(documents, parsing, OneProject.Composer(documents, parsing, libraries, options), libraries,
            options, NullLogger<RenameService>.Instance, OneProject.Registry()), options);

        return (await handler.Handle(new InlayHintParams
        {
            TextDocument = new TextDocumentIdentifier(document.Id.Uri),
            Range = new Range(0, 0, program.Split('\n').Length, 0),
        }, CancellationToken.None))!.ToArray();
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AKindOfHintTurnedOffInVSCode_IsNotAnswered()
    {
        const string program = "10 MsgBox \"Hello\", vbOKOnly\r\n";
        Assert.IsNotEmpty((await HintsAsync(new SdkAppOptions(), program)).Where(hint => hint.Kind == InlayHintKind.Parameter),
            "the arguments are hinted by default");

        var options = await AnsweredAsync("""{ "inlayHints": { "arguments": false } }""");

        Assert.IsEmpty((await HintsAsync(options, program)).Where(hint => hint.Kind == InlayHintKind.Parameter));
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AnIndentationSetInVSCode_IsTheOneADocumentIsFormattedWith()
    {
        Assert.AreNotEqual(2, new SdkAppOptions().Formatting.IndentSpaces, "the indentation by default is another");
        var options = await AnsweredAsync("""{ "formatting": { "indentSpaces": 2 } }""");
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        var document = new WorkspaceDocument("Module1.bas", Root, "Sub A()\r\nIf x Then\r\ny = 1\r\nEnd If\r\nEnd Sub");
        var uri = document.Id.Uri.ToUri();
        documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        parsing.ParseDocumentAsync(uri, Arg.Any<CancellationToken>()).Returns(new ModuleParser().Parse(uri, document.Text));

        var edits = await new DocumentFormattingHandler(new CodeFormattingService(documents, parsing, Options.Create(options)),
                new TextDocumentSelector(new TextDocumentFilter { Pattern = "**/*.bas" }), new IncomingDocumentChanges())
            .Handle(new DocumentFormattingParams { TextDocument = new TextDocumentIdentifier(document.Id.Uri) }, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "  ", "    ", "  " }, edits!.Select(edit => edit.NewText).ToArray());
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AListSetInVSCode_IsTheServersList_ItemForItem()
    {
        var options = await AnsweredAsync("""{ "analysis": { "disabledDiagnostics": [ "RDC01001", "RDC00002" ] } }""");

        CollectionAssert.AreEqual(new[] { "RDC01001", "RDC00002" }, options.Analysis.DisabledDiagnostics);
    }

    // the section is VS Code's too: the extension's own settings are in it (rdcore.platformRoot, rdcore.trace.server), and the server has none of them.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task VSCodesOwnSettingsInTheSection_AreNoneOfTheServersSettings()
    {
        var options = await AnsweredAsync("""{ "platformRoot": "C:\\RDCore", "trace": { "server": "verbose" }, "inlayHints": { "arguments": false } }""");

        var expected = new SdkAppOptions();
        expected.InlayHints.Arguments = false;
        Assert.AreEqual(System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(options));
    }
}
