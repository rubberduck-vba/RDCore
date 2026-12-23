using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Server.Handlers.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Runtime.Composer;
using RDCore.Runtime.Support.Host.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Workspace;
using RDCore.Tests.Workspace;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A file a project lists that leads to another machine (<see cref="ProjectFilePaths"/>) is refused by whoever reads the project, before the file system is
/// asked anything of it: the project opens without it, and the user is told which one it is.
/// </summary>
[TestClass]
public sealed class ProjectFilePathsLoadTests
{
    private const string Plain = @"\\host.example\share\Plain.bas";
    private const string Slashes = "//192.0.2.10/share/Slashes.bas";
    private const string Through = "lnk/Through.bas";

    private static readonly string App = Path.Combine(Path.GetTempPath(), "rdcore-paths-load", "App");
    private static readonly string Other = Path.Combine(Path.GetTempPath(), "rdcore-paths-load", "Other");

    // a project of a module, and of the paths; its folder has a link to a share.
    private static GuardedFileSystem Files(string? source, params string[] paths)
    {
        var files = new GuardedFileSystem((Path.Combine(App, "lnk"), @"\\host.example\share"));
        files.AddFile(Path.Combine(App, ProjectFile.FileName), WorkspaceFoldersLoadTests.ProjectImportedFrom(App, "App", source, ["Main.bas", .. paths]));
        files.AddFile(Path.Combine(App, "Main.bas"), new("Attribute VB_Name = \"Main\"\r\n"));
        files.AddFile(Path.Combine(App, "Second.bas"), new("Attribute VB_Name = \"Second\"\r\n"));
        return files;
    }

    private static string[] ToldBy(ILanguageServerFacade server)
        => [.. server.Window.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<ShowMessageParams>().Select(message => message.Message)];

    [TestMethod]
    [DataRow(null, Plain)]
    [DataRow("App.vbp", Plain)]
    [DataRow(null, Slashes)]
    [DataRow("App.vbp", Slashes)]
    [DataRow(null, Through)]
    [DataRow("App.vbp", Through)]
    public async Task AModuleOnAnotherMachine_IsRefused_InAProjectImportedOrNot_AndTheUserIsTold(string? source, string path)
    {
        var files = Files(source, path);

        var loaded = await new WorkspaceFoldersLoadTests.Loaded(files).LoadAsync(App, App);

        CollectionAssert.AreEqual(new[] { "Main" }, loaded.Names(App), "the project opens without it");
        Assert.AreEqual(new RefusedFile(App, path, LeavesTheMachine: true), loaded.Projects.Refused.Single());
        Assert.HasCount(1, loaded.Projects.Projects[0].ListedFiles(files));
        files.AssertNothingLeft();

        var server = Substitute.For<ILanguageServerFacade>();
        WorkspaceFolderChanges.TellRefused(server, loaded.Projects.Refused);
        Assert.AreEqual(ProjectFilePaths.RefusalOf(App, path), ToldBy(server).Single());
    }

    [TestMethod]
    public async Task AModuleOnAnotherMachine_ThatTheProjectFileGains_IsRefusedAndTold_AndForgottenWhenItLosesIt()
    {
        var files = Files(null);
        var loaded = await new WorkspaceFoldersLoadTests.Loaded(files).LoadAsync(App, App);
        loaded.FileOperations(files, Substitute.For<IProjectFileWriter>());
        var changes = new WatchedFileChanges(loaded.Reload!, loaded.Documents, NullLogger<WatchedFileChanges>.Instance, projects: loaded.Projects);
        var written = new FileEvent { Type = FileChangeType.Changed, Uri = new Uri(Path.Combine(App, ProjectFile.FileName)) };
        var server = Substitute.For<ILanguageServerFacade>();

        files.AddFile(Path.Combine(App, ProjectFile.FileName), WorkspaceFoldersLoadTests.ProjectImportedFrom(App, "App", null, "Main.bas", "Second.bas", Plain, Through));
        await changes.ChangedAsync([written], server);

        CollectionAssert.AreEqual(new[] { "Main", "Second" }, loaded.Names(App));
        CollectionAssert.AreEquivalent(new[] { Plain, Through }, loaded.Projects.Refused.Select(file => file.RelativeUri).ToArray());
        CollectionAssert.IsSubsetOf(new[] { ProjectFilePaths.RefusalOf(App, Plain), ProjectFilePaths.RefusalOf(App, Through) }, ToldBy(server));

        files.AddFile(Path.Combine(App, ProjectFile.FileName), WorkspaceFoldersLoadTests.ProjectImportedFrom(App, "App", null, "Main.bas"));
        await changes.ChangedAsync([written], server);

        Assert.IsEmpty(loaded.Projects.Refused);
        files.AssertNothingLeft();
    }

    // the modules' names are read to tell whether the one that is created has a name of its own, and every path of the other projects to tell what was renamed.
    [TestMethod]
    public async Task AFileCreatedOrRenamed_LeavesWhatIsRefusedAsTheProjectListsIt_Unread()
    {
        var files = Files(null, Plain, Through);
        files.AddFile(Path.Combine(Other, ProjectFile.FileName), WorkspaceFoldersLoadTests.ProjectImportedFrom(Other, "Other", null, "Third.bas", Plain));
        files.AddFile(Path.Combine(Other, "Fourth.bas"), new("Attribute VB_Name = \"Third\"\r\n"));
        files.AddFile(Path.Combine(Other, "Third.bas"), new("Attribute VB_Name = \"Third\"\r\n"));
        var loaded = await new WorkspaceFoldersLoadTests.Loaded(files).LoadAsync(App, App, Other);
        var operations = loaded.FileOperations(files, Substitute.For<IProjectFileWriter>());

        await operations.CreatedAsync([new Uri(Path.Combine(App, "Second.bas"))], CancellationToken.None);
        await operations.RenamedAsync([(new Uri(Path.Combine(Other, "Third.bas")), new Uri(Path.Combine(Other, "Fourth.bas")))], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Main.bas", Plain, Through, "Second.bas" },
            loaded.ProjectFiles.Project.ProjectInfo.Modules.Select(module => module.RelativeUri).ToArray());
        CollectionAssert.AreEqual(new[] { "Fourth.bas", Plain }, loaded.Projects.Projects[1].Project.ProjectInfo.Modules.Select(module => module.RelativeUri).ToArray());
        files.AssertNothingLeft();
    }

    [TestMethod]
    public void TheEnvironmentHost_HasNoSymbolOfAModuleThatIsRefused()
    {
        var files = Files(null);
        var project = new RDCoreProject
        {
            Name = "App",
            Modules = [.. new[] { "Main.bas", Plain, Slashes, Through }.Select(path => new RDCoreModule { RelativeUri = path })],
        };

        var modules = new ProjectSymbolProvider(new Uri(App), project, files).ProvideSymbols().OfType<VBModuleSymbol>().Select(module => module.Name).ToArray();

        CollectionAssert.AreEqual(new[] { "Main" }, modules);
        files.AssertNothingLeft();
    }

    // rdc run, build, bench and compose: a program is not run without one of its modules, as it is not when the module is not there.
    [TestMethod]
    [DataRow(null, Plain)]
    [DataRow("App.vbp", Slashes)]
    [DataRow(null, Through)]
    public async Task AProgram_IsNotLoadedWithoutAModuleThatIsRefused_AndTheMessageNamesIt(string? source, string path)
    {
        var files = Files(source, path);

        var refusal = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ProgramWorkspace.LoadAsync(files, TestProjectFileLoader.Of(files), App));

        Assert.AreEqual(ProjectFilePaths.RefusalOf(App, path), refusal.Message);
        files.AssertNothingLeft();
    }
}
