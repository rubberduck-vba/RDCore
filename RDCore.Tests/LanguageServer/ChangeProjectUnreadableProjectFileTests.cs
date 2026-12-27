using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Commands;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <c>rdcore.changeProject</c> of a workspace whose <c>.rdproj</c> was broken in the editor and saved: the server keeps the project it read before, and the file is
/// the user's text, which no fix replaces.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.2.3 ProjectFile")]
public sealed class ChangeProjectUnreadableProjectFileTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-changeproject-unreadable-ws");
    private static readonly string ProjectFilePath = Path.Combine(Root, ProjectFile.FileName);
    private static readonly string Sheet1 = DocumentUri.FromFileSystemPath(Path.Combine(Root, "A.bas")).ToString();

    private const string Broken = "{ \"ProjectInfo\": { \"Name\": \"A\"\r\n";

    private readonly MockFileSystem _files = new();
    private readonly IServerStateProvider _state = Substitute.For<IServerStateProvider>();
    private readonly ProjectFileService _projectFiles;
    private readonly WorkspaceService _workspace;
    private readonly WorkspaceReloadService _reload;
    private readonly IServerCommandContext _context = Substitute.For<IServerCommandContext>();

    public ChangeProjectUnreadableProjectFileTests()
    {
        _state.State.Returns(ServerState.Initializing);
        var parsing = Substitute.For<IParsingClientService>();
        parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse((Uri)call[0], "Public Sub Foo()\r\nEnd Sub")));
        var host = Substitute.For<IRDCoreClientApp>();
        host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(ProjectReload)] });
        host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new HostProjectReloadResult { Composed = true }));
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(host);

        var documentStates = new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance);
        _projectFiles = new ProjectFileService(NullLogger<ProjectFileService>.Instance, _files.Path, _files.File, TestProjectFileLoader.Of(_files),
            () => SupportedLanguages.RDVBA);
        var documents = new WorkspaceDocumentService(documentStates, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        _workspace = new WorkspaceService(_state, NullLogger<WorkspaceService>.Instance, _files.Path, _files.File, _projectFiles, documents,
            documentStates, () => SupportedLanguages.RDVBA, new WorkspaceProjects(_projectFiles, _files), TestProjectFileLoader.Of(_files));
        _reload = new WorkspaceReloadService(_state, _projectFiles, documents, _workspace, documentStates, parsing, Substitute.For<RDCore.LanguageServer.Symbols.ISymbolSyncService>(),
            orchestration, _files.Path, Substitute.For<IWorkspaceRefresh>(), NullLogger<WorkspaceReloadService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));

        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData("Attribute VB_Name = \"A\"\r\n"));
        Write(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject { Name = "Kept", Modules = [new RDCoreModule { RelativeUri = "A.bas" }] })));
    }

    private void Write(string text) => _files.AddFile(ProjectFilePath, new MockFileData(text));

    private string OnDisk => _files.File.ReadAllText(ProjectFilePath);

    private ChangeProjectCommand Sut() => new(_reload, new InMemoryLibrarySource(new LibraryDescription
    {
        Name = "Excel",
        Origin = new LibraryOrigin { Guid = "{00020813-0000-0000-C000-000000000046}", Version = "1.9" },
    }), _projectFiles, Substitute.For<ILanguageServerFacade>(), NullLogger<ChangeProjectCommand>.Instance);

    private Task FixAsync()
        => Sut().ExecuteAsync(new JArray(Sheet1, JObject.FromObject(new ProjectFix { Title = "Fix it", Changes = [ProjectChange.AddReference("Excel")] })), _context, CancellationToken.None);

    // the workspace as it runs with a readable project file, which the user then breaks and saves: the server reads it again, and keeps the project it had.
    private async Task StartRunningThenBreakTheFileAsync()
    {
        await _workspace.LoadAsync(Root, [Root]);
        _state.State.Returns(ServerState.Running);
        Write(Broken);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => _reload.ReloadAsync(CancellationToken.None));
        Assert.IsNotNull(_projectFiles.Unreadable);
    }

    [TestMethod]
    public async Task AProjectFix_OfAProjectFileThatCannotBeRead_WritesNothing_AndSaysSo()
    {
        await StartRunningThenBreakTheFileAsync();

        var culture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try
        {
            var refused = await Assert.ThrowsAsync<ServerCommandRefusedException>(FixAsync);

            StringAssert.StartsWith(refused.Message, "The project file cannot be read. ");
            StringAssert.Contains(refused.Message, _projectFiles.Unreadable!.Reason);
            Assert.AreEqual(Broken, OnDisk, "the user's text is on disk as they left it");
            Assert.IsNotNull(_projectFiles.Unreadable, "the file is still unreadable: nothing was read again");
            Assert.AreEqual(0, _projectFiles.Project.ProjectInfo.References.Length, "the kept project is not changed either");
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }

    [TestMethod]
    public async Task AProjectFix_OfAProjectFileTheUserRepaired_IsWritten()
    {
        await StartRunningThenBreakTheFileAsync();
        await Assert.ThrowsAsync<ServerCommandRefusedException>(FixAsync);

        Write(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject { Name = "Repaired", Modules = [new RDCoreModule { RelativeUri = "A.bas" }] })));
        await _reload.ReloadAsync(CancellationToken.None);
        Assert.IsNull(_projectFiles.Unreadable);

        await FixAsync();

        StringAssert.Contains(OnDisk, "\"Repaired\"", "the fix is made of the project the user wrote");
        StringAssert.Contains(OnDisk, "\"Excel\"");
    }

    [TestMethod]
    public async Task AProjectFix_OfAReadableProjectFile_IsWritten()
    {
        await _workspace.LoadAsync(Root, [Root]);
        _state.State.Returns(ServerState.Running);

        await FixAsync();

        StringAssert.Contains(OnDisk, "\"Kept\"");
        StringAssert.Contains(OnDisk, "\"Excel\"");
    }
}
