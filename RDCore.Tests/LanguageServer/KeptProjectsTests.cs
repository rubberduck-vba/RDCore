using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Refactoring;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using static RDCore.Tests.LanguageServer.InProcessPlatform;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// What the editor's requests read of the workspace is made once while nothing changes, and made again after each kind of change. The server's own services,
/// over files in memory, of two projects: Game, which the server runs, and Tests, which references it.
/// </summary>
[TestClass]
public sealed class KeptProjectsTests
{
    private const string Rules = "Public Function Shots() As Long | End Function";

    private static async Task<InProcessPlatform> LoadedAsync()
    {
        var platform = new InProcessPlatform(
            ProjectsOf(("Game", [], null, "Rules", Rules), ("Tests", ["Game"], null, "Checks", "Public Sub Check() | End Sub")), "Game", runsOneProgram: false);
        platform.State.OnInitialize();
        await platform.Services.GetRequiredService<IWorkspaceService>().LoadAsync(FolderOf("Game"), [FolderOf("Game"), FolderOf("Tests")]);
        Documents(platform).Open(RulesUri, Module("Rules", Rules), 1);

        // what the parses of the first request change is another state to the second.
        _ = await PartAsync(platform, RulesUri);
        _ = await PartAsync(platform, RulesUri);
        return platform;
    }

    private static string FolderOf(string project) => Path.Combine(InProcessPlatform.Workspace, project);

    private static Uri RulesUri => DocumentUri.FromFileSystemPath(Path.Combine(FolderOf("Game"), "Rules.bas")).ToUri();

    private static Uri ChecksUri => DocumentUri.FromFileSystemPath(Path.Combine(FolderOf("Tests"), "Checks.bas")).ToUri();

    // the project of a document, as a request reads it.
    private static async Task<RenameWorkspace.ProjectPart> PartAsync(InProcessPlatform platform, Uri document)
        => (await platform.Services.GetRequiredService<RenameService>().ComposeAsync(CancellationToken.None))!.DocumentOf(document)!.Value.Part;

    private static bool Knows(RenameWorkspace.ProjectPart part, string name)
        => part.Context.Resolver.ResolveValue(name, ScopeKind.Global, SymbolUri.Root(part.Root)).Symbol is not null;

    [TestMethod]
    public async Task EachProject_IsMadeOnce_WhileNothingChanges()
    {
        await using var platform = await LoadedAsync();
        var (game, tests) = (await PartAsync(platform, RulesUri), await PartAsync(platform, ChecksUri));

        Assert.AreSame(game, await PartAsync(platform, RulesUri), "made again though nothing changed");
        Assert.AreSame(tests, await PartAsync(platform, ChecksUri), "made again though nothing changed");
    }

    [TestMethod]
    public async Task AnEdit_IsReadByTheNextRequest_InItsProjectAndInTheOneThatReferencesIt()
    {
        await using var platform = await LoadedAsync();
        Assert.IsFalse(Knows(await PartAsync(platform, ChecksUri), "Hits"));

        Documents(platform).Change(RulesUri, 2, [new TextDocumentContentChangeEvent { Text = Module("Rules", Rules.Replace("Shots", "Hits")) }]);

        Assert.IsTrue(Knows(await PartAsync(platform, RulesUri), "Hits"));
        Assert.IsTrue(Knows(await PartAsync(platform, ChecksUri), "Hits"));
    }

    [TestMethod]
    public async Task AReferenceThatIsRemoved_GivesNoNamesToTheNextRequest()
    {
        await using var platform = await LoadedAsync();
        var projects = platform.Services.GetRequiredService<IWorkspaceProjects>();
        Assert.IsTrue(Knows(await PartAsync(platform, ChecksUri), "Shots"));
        var file = projects.Projects.Single(project => WorkspacePaths.Same(project.Root, FolderOf("Tests"))).Project;

        projects.Replace(FolderOf("Tests"), file with { ProjectInfo = file.ProjectInfo with { References = [] } });

        Assert.IsFalse(Knows(await PartAsync(platform, ChecksUri), "Shots"));
    }

    [TestMethod]
    public async Task AFormsDocument_ThatIsOpenedChangedOrClosed_IsReadByTheNextRequest()
    {
        await using var platform = await LoadedAsync();
        var forms = platform.Services.GetRequiredService<OpenFormDocuments>();
        var form = DocumentUri.FromFileSystemPath(Path.Combine(FolderOf("Game"), "Board.xaml"));
        foreach (var change in new Action[] { () => forms.Opened(form, "<Form />", 1), () => forms.Changed(form, 2, [new() { Text = "<Form></Form>" }]), () => forms.Closed(form) })
        {
            var before = await PartAsync(platform, RulesUri);

            change();

            Assert.AreNotSame(before, await PartAsync(platform, RulesUri));
        }
    }

    // a module, a project file or a folder that is another, by the way it comes to be: none is missed by what is kept.
    public static IEnumerable<object[]> Changes =>
    [
        ["a module opened", (InProcessPlatform platform) => { Documents(platform).Open(ChecksUri, Module("Checks", ""), 1); return Task.CompletedTask; }],
        ["a module closed", (InProcessPlatform platform) => Documents(platform).CloseAsync(RulesUri)],
        ["a module renamed", (InProcessPlatform platform) =>
        {
            Assert.IsTrue(Documents(platform).Move(new(RulesUri), new(new Uri(RulesUri, "Moved.bas"))));
            return Task.CompletedTask;
        }],
        ["a module removed", (InProcessPlatform platform) => { Documents(platform).Leave(new(RulesUri), FolderOf("Game")); return Task.CompletedTask; }],
        ["a constant of conditional compilation", async (InProcessPlatform platform) =>
        {
            var files = platform.Services.GetRequiredService<IFileSystem>();
            var path = Path.Combine(FolderOf("Game"), ProjectFile.FileName);
            files.File.WriteAllText(path, files.File.ReadAllText(path).Replace("\"ProjectInfo\": {", "\"ProjectInfo\": { \"PrecompilerConstants\": { \"X\": \"1\" }, "));
            await platform.Services.GetRequiredService<IProjectFileService>().LoadAsync(FolderOf("Game"));
        }],
        ["the workspace loaded again", (InProcessPlatform platform)
            => platform.Services.GetRequiredService<IWorkspaceService>().LoadAsync(FolderOf("Game"), [FolderOf("Game"), FolderOf("Tests")])],
    ];

    private static IWorkspaceDocumentService Documents(InProcessPlatform platform) => platform.Services.GetRequiredService<IWorkspaceDocumentService>();

    [TestMethod]
    [DynamicData(nameof(Changes))]
    public async Task AChange_IsReadByTheNextRequest(string what, Func<InProcessPlatform, Task> change)
    {
        await using var platform = await LoadedAsync();
        var before = await PartAsync(platform, ChecksUri);

        await change(platform);

        Assert.AreNotSame(before, await PartAsync(platform, ChecksUri), what);
    }

    [TestMethod]
    public async Task AFolderThatIsRemovedAndAdded_IsReadByTheNextRequest()
    {
        await using var platform = await LoadedAsync();
        var workspace = platform.Services.GetRequiredService<IWorkspaceService>();
        var before = await PartAsync(platform, ChecksUri);

        await workspace.ChangeFoldersAsync([], [FolderOf("Tests")]);
        Assert.IsNull((await platform.Services.GetRequiredService<RenameService>().ComposeAsync(CancellationToken.None))!.DocumentOf(ChecksUri));
        await workspace.ChangeFoldersAsync([FolderOf("Tests")], []);

        Assert.AreNotSame(before, await PartAsync(platform, ChecksUri));
    }

    // the state is read before the modules are: a parse that is replaced while they are read, such as by the choice of another #If branch, is another state.
    [TestMethod]
    public void AParseReplacedWhileTheProjectIsMade_IsReadByTheNextRequest()
    {
        var parsing = Substitute.For<IParsingClientService>();
        var parses = 0L;
        parsing.Changes.Returns(_ => parses);
        var projects = OneProject.Registry();
        var compositions = new WorkspaceCompositionCache();
        var sut = new KeptProjects(Substitute.For<IWorkspaceDocumentService>(), parsing, new(Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenFormDocuments>.Instance),
            projects, compositions);
        var composition = compositions.GetOrCompose(new Uri("file:///c:/ws"), [], new IntrinsicSymbolResolver(), true);
        var part = new RenameWorkspace.ProjectPart(new(composition.Resolver, composition.ScopeTree, []), []) { Root = "ws", Composed = new(composition, []) };

        var state = sut.Now();
        parses++;
        state.Keep(part);

        Assert.IsNull(sut.Now().ProjectAt("ws"));
        sut.Now().Keep(part);
        Assert.AreSame(part, sut.Now().ProjectAt("ws"));
    }
}
