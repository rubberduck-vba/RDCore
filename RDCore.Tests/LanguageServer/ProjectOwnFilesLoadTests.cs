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

    private static async Task<(int ExitCode, string[] Errors)> CliImportAsync(GuardedFileSystem files)
    {
        var writer = Substitute.For<IConsoleMessageWriter>();
        var sut = new RDCore.CLI.App.Commands.ImportProjectCommand(writer, files, new ProjectFileWriter(files), TestProjectFileLoader.Of(files),
            new InMemoryLibrarySource(), Options.Create(new SdkAppOptions()));
        var exitCode = await sut.ExecuteAsync([App, "--force"], CancellationToken.None);
        return (exitCode, [.. writer.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<ConsoleMessageBuilder>()
            .Where(message => message.Kind == MessageKind.Error).Select(message => message.Body)]);
    }

    private static Task<JToken?> ServerImportAsync(GuardedFileSystem files)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(Other);
        var sut = new RDCore.LanguageServer.Workspace.ImportProjectCommand(documents, Substitute.For<IWorkspaceReloadService>(), new ProjectFileWriter(files),
            TestProjectFileLoader.Of(files), new InMemoryLibrarySource(), files, Options.Create(new SdkAppOptions()), Substitute.For<ILanguageServerFacade>(),
            NullLogger<RDCore.LanguageServer.Workspace.ImportProjectCommand>.Instance);
        return sut.ExecuteAsync([new JObject { ["uri"] = DocumentUri.FromFileSystemPath(App).ToString(), ["overwrite"] = true }],
            Substitute.For<IServerCommandContext>(), CancellationToken.None);
    }

    private static async Task<string> ProjectNameAsync(GuardedFileSystem files) => (await TestProjectFileLoader.Of(files).LoadAsync(App)).ProjectInfo.Name;

    [TestMethod]
    [DataRow("App.vbp")]
    [DataRow(".rdproj", DisplayName = "the project file the import writes")]
    public async Task AnImport_OfFilesOnAnotherMachine_IsRefused_AndNamesTheFile(string name)
    {
        var files = Files(Path.Combine(App, name), Elsewhere);

        var (exitCode, errors) = await CliImportAsync(files);

        Assert.AreEqual(1, exitCode);
        StringAssert.Contains(errors.Single(), name);
        files.AssertNothingLeft();

        var refused = await Assert.ThrowsExactlyAsync<ServerCommandRefusedException>(() => ServerImportAsync(files));

        StringAssert.Contains(refused.Message, name);
        files.AssertNothingLeft();
    }

    [TestMethod]
    [DataRow("App.vbp")]
    [DataRow(".rdproj")]
    public async Task AnImport_OfFilesThatAreLinksOnThisMachine_IsMade(string name)
    {
        var files = Files(Path.Combine(App, name), Here);
        Assert.AreEqual(0, (await CliImportAsync(files)).ExitCode);
        Assert.AreEqual("Imported", await ProjectNameAsync(files));

        files = Files(Path.Combine(App, name), Here);
        await ServerImportAsync(files);
        Assert.AreEqual("Imported", await ProjectNameAsync(files));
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
