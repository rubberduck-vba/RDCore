using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Commands;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;
using System.IO.Abstractions.TestingHelpers;
using System.Text;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <c>rdcore.importProject</c> makes the <c>.rdproj</c> of a VB6 project in the folder of its <c>.vbp</c>: the one it names, or the one of a folder, which the
/// user chooses among several; a project file there is replaced only once the user says so.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class ImportProjectCommandTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-import-ws");
    private static readonly string Other = Path.Combine(Path.GetTempPath(), "rdcore-import-other");

    private const string NavalBattle = "Name=\"NavalBattle\"\r\nModule=modMain; modMain.bas\r\nObject={831FDD16-0C5C-11D2-A9FC-0000F8754DA1}#2.0#0; MSCOMCTL.OCX\r\n";

    private readonly MockFileSystem _fileSystem = new();
    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IWorkspaceReloadService _reload = Substitute.For<IWorkspaceReloadService>();
    private readonly IProjectFileWriter _writer = Substitute.For<IProjectFileWriter>();
    private readonly ILanguageServerFacade _server = Substitute.For<ILanguageServerFacade>();
    private readonly Answers _context = new();

    public ImportProjectCommandTests()
    {
        _documents.WorkspaceRoot.Returns(Root);
        _fileSystem.AddDirectory(Root);
        _fileSystem.AddDirectory(Other);
        _reload.ChangeAsync(Arg.Any<Func<ProjectFile, ProjectFile>>(), Arg.Any<CancellationToken>()).Returns(WorkspaceReloadResult.Unchanged);
    }

    // what the user is asked, and what the user answers: the next answer, or none.
    private sealed class Answers : IServerCommandContext
    {
        public List<(string Message, IReadOnlyList<string> Choices)> Asked { get; } = [];
        public Queue<string?> Next { get; } = new();

        public Task<string?> AskAsync(string message, IReadOnlyList<string> choices, CancellationToken token)
        {
            Asked.Add((message, choices));
            return Task.FromResult(Next.Count > 0 ? Next.Dequeue() : null);
        }
    }

    private ImportProjectCommand Sut(IWorkspaceProjects? projects = null)
        => new(_documents, _reload, _writer, TestProjectFileLoader.Of(_fileSystem), new InMemoryLibrarySource(), _fileSystem, Options.Create(new SdkAppOptions()), _server,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ImportProjectCommand>.Instance, projects);

    private void Write(string path, string text) => _fileSystem.AddFile(path, new MockFileData(Encoding.Latin1.GetBytes(text)));

    private static JArray Argument(JToken argument) => new(argument);

    private static string Uri(string path) => DocumentUri.FromFileSystemPath(path).ToString();

    [TestMethod]
    public async Task AVbpOfTheWorkspacesFolder_IsTheWorkspacesProject_AsTheServerWritesIt()
    {
        Write(Path.Combine(Root, "NavalBattle.vbp"), NavalBattle);

        var answer = (JObject)(await Sut().ExecuteAsync(Argument(Uri(Path.Combine(Root, "NavalBattle.vbp"))), _context, CancellationToken.None))!;

        var change = (Func<ProjectFile, ProjectFile>)_reload.ReceivedCalls().Single().GetArguments()[0]!;
        var project = change(new ProjectFile(Root)).ProjectInfo;
        Assert.AreEqual("NavalBattle", project.Name);
        CollectionAssert.AreEqual(new[] { "modMain.bas" }, project.Modules.Select(module => module.RelativeUri).ToArray());
        await _writer.DidNotReceive().SaveAsync(Arg.Any<ProjectFile>(), Arg.Any<CancellationToken>());

        Assert.AreEqual("NavalBattle", answer.Value<string>("name"));
        Assert.AreEqual(Uri(Path.Combine(Root, ProjectFile.FileName)), answer.Value<string>("projectFile"));
        var note = (JObject)answer["notes"]!.Single();
        Assert.AreEqual("Control", note.Value<string>("kind"));
        Assert.AreEqual("MSCOMCTL.OCX", note.Value<string>("subject"));
        Assert.IsFalse(string.IsNullOrEmpty(note.Value<string>("message")));
        Assert.IsEmpty(_context.Asked, "nothing to replace, nothing to choose");
    }

    // a client that keeps a .vbp and a .rdproj in step imports the .vbp again after each change, asks its user nothing, and loses none of the platform's
    // own settings.
    [TestMethod]
    public async Task AReimportThatOverwrites_AsksNothing_AndKeepsWhatTheVbpDoesNotDescribe()
    {
        Write(Path.Combine(Other, "NavalBattle.vbp"), NavalBattle);
        await new ProjectFileWriter(_fileSystem).SaveAsync(new ProjectFile(Other, new RDCoreProject { Name = "Old" }) with { Configuration = ["rdcore.settings.json"] });

        await Sut().ExecuteAsync(Argument(new JObject { ["uri"] = Uri(Path.Combine(Other, "NavalBattle.vbp")), ["overwrite"] = true }), _context, CancellationToken.None);

        Assert.IsEmpty(_context.Asked, "no window/showMessageRequest");
        await _writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(project => project.ProjectInfo.Name == "NavalBattle"
            && project.Configuration.SequenceEqual(new[] { "rdcore.settings.json" })), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AReimportOfTheWorkspacesFolder_KeepsWhatTheVbpDoesNotDescribe()
    {
        Write(Path.Combine(Root, "NavalBattle.vbp"), NavalBattle);

        await Sut().ExecuteAsync(Argument(new JObject { ["uri"] = Uri(Path.Combine(Root, "NavalBattle.vbp")), ["overwrite"] = true }), _context, CancellationToken.None);

        var change = (Func<ProjectFile, ProjectFile>)_reload.ReceivedCalls().Single().GetArguments()[0]!;
        var project = change(new ProjectFile(Root, new RDCoreProject { Name = "Old" }) with { Configuration = ["rdcore.settings.json"] });
        Assert.AreEqual("NavalBattle", project.ProjectInfo.Name);
        CollectionAssert.AreEqual(new[] { "rdcore.settings.json" }, project.Configuration);
    }

    // what the file system refuses is a refusal said on one line, which a client shows as it is: a read-only .rdproj, in the workspace's folder or another.
    [TestMethod]
    [DataRow(true, DisplayName = "the workspace's project file")]
    [DataRow(false, DisplayName = "another folder's")]
    public async Task AProjectFileThatCannotBeWritten_IsARefusal_OnOneLine(bool workspace)
    {
        var folder = workspace ? Root : Other;
        Write(Path.Combine(folder, "NavalBattle.vbp"), NavalBattle);
        var denied = new UnauthorizedAccessException($"Access to the path '{Path.Combine(folder, ProjectFile.FileName)}' is denied.");
        _reload.ChangeAsync(Arg.Any<Func<ProjectFile, ProjectFile>>(), Arg.Any<CancellationToken>())
            .Returns<WorkspaceReloadResult?>(_ => throw new ProjectFileNotWrittenException(denied));
        _writer.SaveAsync(Arg.Any<ProjectFile>(), Arg.Any<CancellationToken>()).Returns(_ => throw denied);

        var refused = await Assert.ThrowsAsync<ServerCommandRefusedException>(() => Sut().ExecuteAsync(
            Argument(new JObject { ["uri"] = Uri(Path.Combine(folder, "NavalBattle.vbp")), ["text"] = NavalBattle, ["overwrite"] = true }), _context, CancellationToken.None));

        // the path is the one of the .vbp's URI, whose drive a file URI spells in lowercase.
        Assert.AreEqual(VbpImportText.NotWritten(Path.Combine(folder, ProjectFile.FileName), denied), refused.Message, ignoreCase: true);
        Assert.DoesNotContain("\n", refused.Message);
    }

    // the project file is written, and a module it lists cannot be read as the workspace is made what it lists: that is not a project file that was not written.
    [TestMethod]
    public async Task AModuleThatCannotBeReadOnceTheProjectFileIsWritten_IsARefusal_ThatSaysTheFileWasWritten()
    {
        Write(Path.Combine(Root, "NavalBattle.vbp"), NavalBattle);
        var locked = new IOException("The process cannot access the file 'modMain.bas' because it is being used by another process.");
        _reload.ChangeAsync(Arg.Any<Func<ProjectFile, ProjectFile>>(), Arg.Any<CancellationToken>()).Returns<WorkspaceReloadResult?>(_ => throw locked);

        var refused = await Assert.ThrowsAsync<ServerCommandRefusedException>(() => Sut().ExecuteAsync(
            Argument(new JObject { ["uri"] = Uri(Path.Combine(Root, "NavalBattle.vbp")), ["text"] = NavalBattle, ["overwrite"] = true }), _context, CancellationToken.None));

        Assert.AreEqual(VbpImportText.NotReloaded(Path.Combine(Root, ProjectFile.FileName), locked), refused.Message, ignoreCase: true);
        StringAssert.Contains(VbpImportText.NotReloaded("ws/.rdproj", locked, System.Globalization.CultureInfo.InvariantCulture), "was written");
        await _writer.DidNotReceiveWithAnyArgs().SaveAsync(default!, default);
    }

    [TestMethod]
    public async Task AVbpThatCannotBeRead_IsARefusal_OnOneLine()
    {
        _fileSystem.AddFile(Path.Combine(Other, "Locked.vbp"), new MockFileData(NavalBattle) { AllowedFileShare = FileShare.None });

        var refused = await Assert.ThrowsAsync<ServerCommandRefusedException>(
            () => Sut().ExecuteAsync(Argument(Uri(Path.Combine(Other, "Locked.vbp"))), _context, CancellationToken.None));

        StringAssert.StartsWith(refused.Message, VbpImportText.NotRead(Path.Combine(Other, "Locked.vbp"), new IOException("x"))[..^1], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\n", refused.Message);
    }

    [TestMethod]
    public void AFileTheFileSystemRefuses_IsSaid_InTheLanguageOfTheReader()
    {
        var denied = new UnauthorizedAccessException("Access is denied.");

        Assert.AreEqual("Couldn't write 'ws/.rdproj': access to the file is denied.", VbpImportText.NotWritten("ws/.rdproj", denied, System.Globalization.CultureInfo.InvariantCulture));
        Assert.AreEqual("Impossible d'écrire « ws/.rdproj » : l'accès au fichier est refusé.", VbpImportText.NotWritten("ws/.rdproj", denied, System.Globalization.CultureInfo.GetCultureInfo("fr-CA")));
        Assert.AreEqual("Couldn't read 'x.vbp': the disk is gone", VbpImportText.NotRead("x.vbp", new IOException("the disk is gone\r\n   at Somewhere()"), System.Globalization.CultureInfo.InvariantCulture));
    }

    [TestMethod]
    public async Task AProjectFileThatCannotBeRead_IsReplacedWhole()
    {
        Write(Path.Combine(Other, "NavalBattle.vbp"), NavalBattle);
        Write(Path.Combine(Other, ProjectFile.FileName), "this is no JSON");

        await Sut().ExecuteAsync(Argument(new JObject { ["uri"] = Uri(Path.Combine(Other, "NavalBattle.vbp")), ["overwrite"] = true }), _context, CancellationToken.None);

        await _writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(project => project.ProjectInfo.Name == "NavalBattle" && project.Configuration.Length == 0),
            Arg.Any<CancellationToken>());
    }

    // the workspace an import changes is changed as any change of the project is, which asks the client to refresh what it shows (WorkspaceReloadServiceTests).

    // a file the .vbp lists outside its folder is a module of its project when the client gave the folder that holds it; the project is an import of the .vbp,
    // and stays one when it is imported again.
    [TestMethod]
    public async Task AFileInAnotherWorkspaceFolder_IsAModuleOfTheProject_AndOneInNoneIsNoted()
    {
        Write(Path.Combine(Root, "NavalBattle.vbp"),
            $"Name=\"NavalBattle\"\r\nModule=Util; ..\\{Path.GetFileName(Other)}\\Util.bas\r\nModule=Gone; ..\\rdcore-import-elsewhere\\Gone.bas\r\n");
        var projects = Substitute.For<IWorkspaceProjects>();
        projects.Folders.Returns(new WorkspaceFolders([Root, Other]));

        var answer = (JObject)(await Sut(projects).ExecuteAsync(Argument(Uri(Path.Combine(Root, "NavalBattle.vbp"))), _context, CancellationToken.None))!;

        var change = (Func<ProjectFile, ProjectFile>)_reload.ReceivedCalls().Single().GetArguments()[0]!;
        var imported = change(new ProjectFile(Root)).ProjectInfo;
        CollectionAssert.AreEqual(new[] { $"../{Path.GetFileName(Other)}/Util.bas" }, imported.Modules.Select(module => module.RelativeUri).ToArray());
        Assert.AreEqual("NavalBattle.vbp", imported.SourceProject);
        Assert.AreEqual("NavalBattle.vbp", change(new ProjectFile(Root, imported)).ProjectInfo.SourceProject);
        var note = (JObject)answer["notes"]!.Single();
        Assert.AreEqual(nameof(VbpImportNoteKind.OutsideProjectFolder), note.Value<string>("kind"));
        Assert.AreEqual(@"..\rdcore-import-elsewhere\Gone.bas", note.Value<string>("subject"));
    }

    [TestMethod]
    public async Task AVbpOfAnotherFolder_IsWrittenThere()
    {
        Write(Path.Combine(Other, "NavalBattle.vbp"), NavalBattle);

        await Sut().ExecuteAsync(Argument(Uri(Path.Combine(Other, "NavalBattle.vbp"))), _context, CancellationToken.None);

        // the folder is the one of the .vbp's URI, whose drive a file URI spells in lowercase.
        await _writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(project => string.Equals(project.Uri, Other, StringComparison.OrdinalIgnoreCase) && project.ProjectInfo.Name == "NavalBattle"
            && project.ProjectInfo.SourceProject == "NavalBattle.vbp"),
            Arg.Any<CancellationToken>());
        await _reload.DidNotReceive().ChangeAsync(Arg.Any<Func<ProjectFile, ProjectFile>>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task TheTextTheClientSends_IsTheVbps()
    {
        await Sut().ExecuteAsync(Argument(new JObject { ["uri"] = Uri(Path.Combine(Other, "Unsaved.vbp")), ["text"] = "Name=\"Unsaved\"" }),
            _context, CancellationToken.None);

        await _writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(project => project.ProjectInfo.Name == "Unsaved"), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    [DataRow(null, DisplayName = "the user chooses nothing")]
    [DataRow("Cancel", DisplayName = "the user cancels")]
    public async Task AProjectFileThere_IsNotReplaced_UnlessTheUserSaysSo(string? answer)
    {
        Write(Path.Combine(Other, "NavalBattle.vbp"), NavalBattle);
        Write(Path.Combine(Other, ProjectFile.FileName), "{}");
        _context.Next.Enqueue(answer);

        await Assert.ThrowsAsync<ServerCommandRefusedException>(() => Sut().ExecuteAsync(Argument(Uri(Path.Combine(Other, "NavalBattle.vbp"))), _context, CancellationToken.None));

        Assert.HasCount(1, _context.Asked);
        CollectionAssert.AreEqual(new[] { VbpImportText.Replace(), VbpImportText.Cancel() }, _context.Asked[0].Choices.ToArray());
        await _writer.DidNotReceive().SaveAsync(Arg.Any<ProjectFile>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AProjectFileThere_IsReplaced_WhenTheUserSaysSo_OrTheClientSaysOverwrite()
    {
        Write(Path.Combine(Other, "NavalBattle.vbp"), NavalBattle);
        Write(Path.Combine(Other, ProjectFile.FileName), "{}");
        _context.Next.Enqueue(VbpImportText.Replace());

        await Sut().ExecuteAsync(Argument(Uri(Path.Combine(Other, "NavalBattle.vbp"))), _context, CancellationToken.None);
        await Sut().ExecuteAsync(Argument(new JObject { ["uri"] = Uri(Path.Combine(Other, "NavalBattle.vbp")), ["overwrite"] = true }), _context, CancellationToken.None);

        Assert.HasCount(1, _context.Asked, "overwrite asks nothing");
        await _writer.Received(2).SaveAsync(Arg.Any<ProjectFile>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AFolderOfSeveralProjects_AsksWhichOne()
    {
        Write(Path.Combine(Other, "Alpha.vbp"), "Name=\"Alpha\"");
        Write(Path.Combine(Other, "Bravo.vbp"), "Name=\"Bravo\"");
        _context.Next.Enqueue("Bravo.vbp");

        await Sut().ExecuteAsync(Argument(Uri(Other)), _context, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Alpha.vbp", "Bravo.vbp" }, _context.Asked.Single().Choices.ToArray());
        await _writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(project => project.ProjectInfo.Name == "Bravo"), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task NoArgument_IsTheWorkspacesFolder()
    {
        Write(Path.Combine(Root, "NavalBattle.vbp"), NavalBattle);

        await Sut().ExecuteAsync(null, _context, CancellationToken.None);

        await _reload.Received(1).ChangeAsync(Arg.Any<Func<ProjectFile, ProjectFile>>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AFolderWithNoProject_IsRefused()
        => await Assert.ThrowsAsync<ServerCommandRefusedException>(() => Sut().ExecuteAsync(Argument(Uri(Other)), _context, CancellationToken.None));
}
