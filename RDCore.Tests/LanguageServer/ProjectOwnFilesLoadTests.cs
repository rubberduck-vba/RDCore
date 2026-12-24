using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.External.Settings;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Runtime.Composer;
using RDCore.SDK.Server.Commands;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Workspace;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A <c>.rdproj</c>, a <c>.vbp</c> or a settings file that is a link to another machine (<see cref="ProjectFilePaths.ThrowIfRefused"/>) is neither read, nor
/// replaced, nor written by whoever opens or imports the project; one that stays on this machine is a file like any other.
/// </summary>
[TestClass]
public sealed class ProjectOwnFilesLoadTests
{
    private const string Elsewhere = @"\\host.example\share\Linked";
    private const string Here = "../Shared/Linked";
    private const string Vbp = "Name=\"Imported\"\r\nModule=Main; Main.bas\r\n";

    private static readonly string App = Path.Combine(Path.GetTempPath(), "rdcore-own-files-load", "App");
    private static readonly string Other = Path.Combine(Path.GetTempPath(), "rdcore-own-files-load", "Other");

    // two projects, and the .vbp of the first; one file of them is a link.
    private static GuardedFileSystem Files(string link, string target)
    {
        var files = new GuardedFileSystem((link, target));
        files.AddFile(Path.Combine(App, "Main.bas"), new("Attribute VB_Name = \"Main\"\r\n"));
        files.AddFile(Path.Combine(App, "App.vbp"), new(Vbp));
        files.AddFile(Path.Combine(App, "appsettings.json"), new("""{ "A": "b" }"""));
        files.AddFile(Path.Combine(App, "lnk", "more.json"), new("""{ "A": "b" }"""));
        files.AddFile(Path.Combine(App, ProjectFile.FileName), WorkspaceFoldersLoadTests.ProjectImportedFrom(App, "App", null, "Main.bas"));
        files.AddFile(Path.Combine(Other, ProjectFile.FileName), WorkspaceFoldersLoadTests.ProjectImportedFrom(Other, "Other", null));
        files.StartNoting();
        return files;
    }

    // a project file that is not valid is offered to be regenerated: moved aside, and written again.
    [TestMethod]
    [DataRow(true, DisplayName = "the first folder's")]
    [DataRow(false, DisplayName = "another folder's")]
    public async Task AProjectFileOnAnotherMachine_FailsTheOpen_AndIsNotOfferedToBeRegenerated(bool first)
    {
        var path = Path.Combine(first ? App : Other, ProjectFile.FileName);
        var files = Files(path, Elsewhere);
        var before = files.AllFiles.ToArray();
        var loaded = new WorkspaceFoldersLoadTests.Loaded(files);
        await Assert.ThrowsExactlyAsync<ProjectFileRefusedException>(() => loaded.LoadAsync(App, App, Other));
        var asked = 0;

        var refused = await Assert.ThrowsExactlyAsync<ProjectFileRefusedException>(() => loaded.Workspace.LoadAsync(App, [App, Other], (_, choices, _) =>
        {
            asked++;
            return Task.FromResult<string?>(choices[0]);
        }));

        StringAssert.Contains(refused.Message, ProjectFile.FileName);
        Assert.AreEqual(0, asked);
        CollectionAssert.AreEquivalent(before, files.AllFiles.ToArray());
        files.AssertNothingLeft();
    }

    // the project file of a project that is loaded may be replaced by a link before the server writes it.
    [TestMethod]
    public async Task AProjectFileThatBecameALinkToAnotherMachine_IsNotWritten()
    {
        var files = Files(Path.Combine(App, ProjectFile.FileName), Elsewhere);
        var loader = Substitute.For<IProjectFileLoader>();
        loader.LoadOrSynthesizeAsync(App, Arg.Any<SupportedLanguage>(), Arg.Any<CancellationToken>()).Returns(new ProjectFile(App, new RDCoreProject()));
        var sut = new ProjectFileService(NullLogger<ProjectFileService>.Instance, files.Path, files.File, loader, () => SupportedLanguages.RDVBA);
        await sut.LoadAsync(App);
        sut.Update(sut.Project);

        await Assert.ThrowsExactlyAsync<ProjectFileRefusedException>(sut.SaveAsync);

        files.AssertNothingLeft();
    }

    private static async Task<(int ExitCode, string[] Errors)> CliImportAsync(GuardedFileSystem files, string path)
    {
        var writer = Substitute.For<IConsoleMessageWriter>();
        var sut = new RDCore.CLI.App.Commands.ImportProjectCommand(writer, files, new ProjectFileWriter(files), TestProjectFileLoader.Of(files),
            new InMemoryLibrarySource(), Options.Create(new SdkAppOptions()));
        var exitCode = await sut.ExecuteAsync([path, "--force"], CancellationToken.None);
        return (exitCode, [.. writer.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<ConsoleMessageBuilder>()
            .Where(message => message.Kind == MessageKind.Error).Select(message => message.Body)]);
    }

    private static Task<JToken?> ServerImportAsync(GuardedFileSystem files, string path, string? text = null)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(Other);
        var sut = new RDCore.LanguageServer.Workspace.ImportProjectCommand(documents, Substitute.For<IWorkspaceReloadService>(), new ProjectFileWriter(files),
            TestProjectFileLoader.Of(files), new InMemoryLibrarySource(), files, Options.Create(new SdkAppOptions()), Substitute.For<ILanguageServerFacade>(),
            NullLogger<RDCore.LanguageServer.Workspace.ImportProjectCommand>.Instance);
        return sut.ExecuteAsync([new JObject { ["uri"] = DocumentUri.FromFileSystemPath(path).ToString(), ["text"] = text, ["overwrite"] = true }],
            Substitute.For<IServerCommandContext>(), CancellationToken.None);
    }

    private static async Task<string> ProjectNameAsync(GuardedFileSystem files) => (await TestProjectFileLoader.Of(files).LoadAsync(App)).ProjectInfo.Name;

    // whether a .vbp named by itself is there, or is a folder, is asked of the machine it leads to.
    [TestMethod]
    [DataRow("App.vbp", "")]
    [DataRow("App.vbp", "App.vbp", DisplayName = "the .vbp, named by itself")]
    [DataRow(".rdproj", "", DisplayName = "the project file the import writes")]
    public async Task AnImport_OfFilesOnAnotherMachine_IsRefused_AndNamesTheFile(string name, string given)
    {
        var files = Files(Path.Combine(App, name), Elsewhere);
        var path = Path.Combine(App, given);

        var (exitCode, errors) = await CliImportAsync(files, path);

        Assert.AreEqual(1, exitCode);
        StringAssert.Contains(errors.Single(), name);
        files.AssertNothingLeft();

        var refused = await Assert.ThrowsExactlyAsync<ServerCommandRefusedException>(() => ServerImportAsync(files, path));

        StringAssert.Contains(refused.Message, name);
        files.AssertNothingLeft();
    }

    // a folder the user names is the user's choice, wherever it leads.
    [TestMethod]
    [DataRow("App.vbp", "", Here)]
    [DataRow("App.vbp", "App.vbp", Here, DisplayName = "the .vbp, named by itself")]
    [DataRow(".rdproj", "", Here)]
    [DataRow("", "", Elsewhere, DisplayName = "a folder on another machine, named by the user")]
    public async Task AnImport_OfFilesThatStayWhereTheUserOpensThem_IsMade(string name, string given, string target)
    {
        var link = Path.Combine(App, name);
        var path = Path.Combine(App, given);
        var files = Files(link, target);
        Assert.AreEqual(0, (await CliImportAsync(files, path)).ExitCode);
        Assert.AreEqual("Imported", await ProjectNameAsync(files));

        files = Files(link, target);
        await ServerImportAsync(files, path);
        Assert.AreEqual("Imported", await ProjectNameAsync(files));
    }

    [TestMethod]
    public async Task AnImport_OfAProjectOnAnotherMachine_WhoseTextTheClientGives_IsMadeOfTheText()
    {
        var files = Files(Path.Combine(App, "App.vbp"), Elsewhere);

        await ServerImportAsync(files, Path.Combine(App, "App.vbp"), Vbp);

        Assert.AreEqual("Imported", await ProjectNameAsync(files));
        files.AssertNothingLeft();
    }

    // what rdc run, build, compose and bench are given.
    [TestMethod]
    [DataRow("App.vbp")]
    [DataRow(".rdproj")]
    [DataRow("Main.bas")]
    public async Task AFileOnAnotherMachine_NamedByItself_IsNotLoadedAsAProgram_AndIsNamed(string name)
    {
        var files = Files(Path.Combine(App, name), Elsewhere);

        var refused = await Assert.ThrowsExactlyAsync<ProjectFileRefusedException>(
            () => ProgramWorkspace.LoadAsync(files, TestProjectFileLoader.Of(files), Path.Combine(App, name)));

        StringAssert.Contains(refused.Message, name);
        files.AssertNothingLeft();
        files = Files(Path.Combine(App, name), Here);
        var loaded = await ProgramWorkspace.LoadAsync(files, TestProjectFileLoader.Of(files), Path.Combine(App, name));
        CollectionAssert.AreEqual(new[] { "Main" }, loaded.Modules.Select(module => module.Name).ToArray());
    }

    // the name a project file that cannot be read is kept under is one that no file has.
    [TestMethod]
    public async Task ABackupNameThatIsALinkToAnotherMachine_IsTaken()
    {
        var files = Files(Path.Combine(App, ProjectFile.FileName + ".bak"), Elsewhere);
        files.AddFile(Path.Combine(App, ProjectFile.FileName), new("{"));
        files.StartNoting();
        var loaded = new WorkspaceFoldersLoadTests.Loaded(files);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => loaded.LoadAsync(App, App));

        await loaded.Workspace.LoadAsync(App, [App], (_, choices, _) => Task.FromResult<string?>(choices[0]));

        Assert.AreEqual("{", files.File.ReadAllText(Path.Combine(App, ProjectFile.FileName + ".1.bak")));
        files.AssertNothingLeft();
    }

    [TestMethod]
    [DataRow(null, "appsettings.json")]
    [DataRow("lnk/more.json", "lnk", DisplayName = "in a folder that is a link")]
    public void ASettingsFileOnAnotherMachine_IsNeitherReadNorWritten(string? file, string link)
    {
        var files = Files(Path.Combine(App, link), Elsewhere);
        var refused = new JsonWorkspaceSettings(files, App);

        Assert.ThrowsExactly<ProjectFileRefusedException>(() => refused.Get("A", file));
        Assert.ThrowsExactly<ProjectFileRefusedException>(() => refused.GetAll("A", file));
        Assert.ThrowsExactly<ProjectFileRefusedException>(() => refused.Save("A", "c", file));
        Assert.ThrowsExactly<ProjectFileRefusedException>(() => refused.Delete("A", file));
        files.AssertNothingLeft();

        Assert.AreEqual("b", new JsonWorkspaceSettings(Files(Path.Combine(App, link), Here), App).Get("A", file));
    }
}
