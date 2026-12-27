using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Server.Handlers.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The files a client created, renamed or deleted (<c>workspace/didCreateFiles</c>, <c>didRenameFiles</c>, <c>didDeleteFiles</c>), and what the project is made
/// of them: a source file is a module, a folder that holds one is a folder of the project, and what is outside the workspace or in a dot folder is nothing of it.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class WorkspaceFileOperationServiceTests
{
    // an absolute path the URI ctor accepts on both Windows and the Linux CI runner.
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-fileops-ws");

    private readonly MockFileSystem _files = new();
    private readonly IWorkspaceReloadService _reload = Substitute.For<IWorkspaceReloadService>();
    private readonly WorkspaceFileOperationService _sut;
    private ProjectFile _project;

    public WorkspaceFileOperationServiceTests()
    {
        _project = new ProjectFile(Root, new RDCoreProject
        {
            Name = "Ops",
            Modules = [Module("A.bas"), Module("src/B.cls"), new RDCoreModule { RelativeUri = "src/Sheet1.doccls", Super = DocClassType.ExcelWorksheet }],
            Folders = ["src"],
        });
        Write("A.bas", "A");
        Write("src/B.cls", "B");
        Write("src/Sheet1.doccls", "Sheet1");

        // the change is made of the project as it is, as the reload service makes it.
        _reload.BeginChangeAsync(Arg.Any<Func<ProjectFile, ProjectFile>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _project = ((Func<ProjectFile, ProjectFile>)call[0])(_project);
            var done = new WorkspaceReloadResult(0, 0, false, false);
            return Task.FromResult<WorkspaceReloadStep?>(new WorkspaceReloadStep(done, Task.FromResult(done)));
        });

        _sut = new WorkspaceFileOperationService(_reload, Substitute.For<IProjectFileService>(), _files.Path, _files.File, _files.Directory, () => SupportedLanguages.RDVBA, OneProject.Registry(), Substitute.For<IProjectFileWriter>(), Substitute.For<IWorkspaceDocumentService>(), Substitute.For<RDCore.LanguageServer.Workspace.States.IDocumentStateProvider>(),
            NullLogger<WorkspaceFileOperationService>.Instance);
    }

    private static RDCoreModule Module(string relativeUri) => new() { RelativeUri = relativeUri };

    private void Write(string relativePath, string moduleName)
        => _files.AddFile(Path.Combine(Root, relativePath), new MockFileData($"Attribute VB_Name = \"{moduleName}\"\r\nOption Explicit\r\n"));

    private static Uri UriOf(string relativePath) => new(Path.Combine(Root, relativePath));

    private string[] Modules => [.. _project.ProjectInfo.Modules.Select(module => module.RelativeUri)];

    [TestMethod]
    public async Task ACreatedSourceFile_IsAModule_InTheFoldersItIsIn()
    {
        Write("lib/io/New.bas", "New");

        var result = await _sut.CreatedAsync([UriOf("lib/io/New.bas")], CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.IsEmpty(result.NotAdded);
        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls", "lib/io/New.bas" }, Modules);
        CollectionAssert.AreEqual(new[] { "lib", "lib/io", "src" }, _project.ProjectInfo.Folders);
    }

    [TestMethod]
    public async Task ACreatedFileThatIsNotASourceFile_IsNothingOfTheProject()
    {
        _files.AddFile(Path.Combine(Root, "README.md"), new MockFileData("# Ops"));

        await _sut.CreatedAsync([UriOf("README.md")], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls" }, Modules);
    }

    [TestMethod]
    public async Task ACreatedFileThatDeclaresTheNameOfAModuleTheProjectHas_IsNotAdded_AndSaysWhy()
    {
        Write("Copy of A.bas", "a");

        var result = await _sut.CreatedAsync([UriOf("Copy of A.bas")], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls" }, Modules);
        Assert.AreEqual(("Copy of A.bas", "a"), result!.NotAdded.Single());
    }

    [TestMethod]
    public async Task ACreatedFolder_IsAddedWithTheSourceFilesItHolds_ButNotWhatADotFolderHolds()
    {
        Write("lib/X.bas", "X");
        Write("lib/sub/Y.cls", "Y");
        Write("lib/.cache/Z.bas", "Z");

        await _sut.CreatedAsync([UriOf("lib")], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls", "lib/X.bas", "lib/sub/Y.cls" }, Modules);
        CollectionAssert.AreEqual(new[] { "lib", "lib/sub", "src" }, _project.ProjectInfo.Folders);
    }

    [TestMethod]
    public async Task ARenamedModule_IsListedWhereItIsNow_AndADocumentModuleKeepsItsDocumentClass()
    {
        await _sut.RenamedAsync([(UriOf("src/Sheet1.doccls"), UriOf("Sheets/Sheet1.doccls"))], CancellationToken.None);

        var moved = _project.ProjectInfo.Modules.Single(module => module.RelativeUri == "Sheets/Sheet1.doccls");
        Assert.AreEqual(DocClassType.ExcelWorksheet, moved.Super);
        CollectionAssert.AreEqual(new[] { "Sheets", "src" }, _project.ProjectInfo.Folders);
    }

    [TestMethod]
    public async Task ARenamedFolder_IsRenamedWithWhatItHolds()
    {
        await _sut.RenamedAsync([(UriOf("src"), UriOf("lib"))], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas", "lib/B.cls", "lib/Sheet1.doccls" }, Modules);
        CollectionAssert.AreEqual(new[] { "lib" }, _project.ProjectInfo.Folders);
    }

    [TestMethod]
    public async Task AModuleRenamedToWhatIsNotASourceFile_IsNoLongerAModule()
    {
        await _sut.RenamedAsync([(UriOf("A.bas"), UriOf("A.bas.txt"))], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "src/B.cls", "src/Sheet1.doccls" }, Modules);
    }

    [TestMethod]
    public async Task AFileRenamedToASourceFile_IsAModule()
    {
        Write("Notes.bas", "Notes");

        await _sut.RenamedAsync([(UriOf("Notes.txt"), UriOf("Notes.bas"))], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls", "Notes.bas" }, Modules);
    }

    [TestMethod]
    public async Task ADeletedFolder_IsRemovedWithWhatItHeld()
    {
        await _sut.DeletedAsync([UriOf("src")], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas" }, Modules);
        Assert.IsEmpty(_project.ProjectInfo.Folders);
    }

    [TestMethod]
    public async Task ADeletedModule_IsRemoved_AndAFileOfTheSameNameElsewhereIsNot()
    {
        await _sut.DeletedAsync([UriOf("B.cls")], CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls" }, Modules);

        await _sut.DeletedAsync([UriOf("src/B.cls")], CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "A.bas", "src/Sheet1.doccls" }, Modules);
    }

    [TestMethod]
    public async Task AModuleDeleted_ByAClientThatEscapesTheDriveColon_IsRemoved_AndTheOthersStay()
    {
        var handler = new DidDeleteWorkspaceFilesHandler(_sut, Substitute.For<ILanguageServerFacade>(), NullLogger<DidDeleteWorkspaceFilesHandler>.Instance);

        var deleted = new DidDeleteFileParams { Files = new Container<FileDelete>(new FileDelete { Uri = ClientUriOf("A.bas") }) };

        await handler.Handle(deleted, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "src/B.cls", "src/Sheet1.doccls" }, Modules);
    }

    [TestMethod]
    public async Task AModuleCreated_ByAClientThatEscapesTheDriveColon_IsAdded()
    {
        Write("New.bas", "New");
        var handler = new DidCreateWorkspaceFilesHandler(_sut, Substitute.For<ILanguageServerFacade>(), NullLogger<DidCreateWorkspaceFilesHandler>.Instance);

        var created = new DidCreateFileParams { Files = new Container<FileCreate>(new FileCreate { Uri = ClientUriOf("New.bas") }) };

        await handler.Handle(created, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls", "New.bas" }, Modules);
    }

    // VS Code sends file:///c%3A/... for a file on drive C:.
    private static Uri ClientUriOf(string relativePath)
        => new("file://" + (Root.Contains(':') ? "/" : string.Empty) + Root.Replace(":", "%3A").Replace('\\', '/') + "/" + relativePath);

    [TestMethod]
    public async Task WhatIsOutsideTheWorkspace_InADotFolder_OrTheProjectFile_IsNothingOfTheProject()
    {
        var outside = Path.Combine(Path.GetTempPath(), "rdcore-fileops-elsewhere", "Far.bas");
        _files.AddFile(outside, new MockFileData("Attribute VB_Name = \"Far\"\r\n"));
        Write(".vscode/Tool.bas", "Tool");

        await _sut.CreatedAsync([new Uri(outside), UriOf(".vscode/Tool.bas"), UriOf(ProjectFile.FileName)], CancellationToken.None);
        await _sut.DeletedAsync([UriOf(ProjectFile.FileName)], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls" }, Modules);
    }

    [TestMethod]
    public void TheFileOperationsTheServerAsksToBeTold_IncludeTheCompanionFilesOfForms()
    {
        var globs = WorkspaceFileOperationFilters.All.Select(filter => filter.Pattern!.Glob).ToArray();

        CollectionAssert.Contains(globs, "**/*.frx");
        CollectionAssert.Contains(globs, "**/*.xaml");
    }

    [TestMethod]
    public async Task ACompanionFileRenamedWithItsForm_IsListedUnderItsNewName_AndACreatedOneIsNotListed()
    {
        _project = _project with { ProjectInfo = _project.ProjectInfo with { OtherFiles = [new RDCoreFile { RelativeUri = "Form1.frx" }] } };
        _files.AddFile(Path.Combine(Root, "Form3.frx"), new MockFileData([1]));

        await _sut.RenamedAsync([(UriOf("Form1.frm"), UriOf("Form2.frm")), (UriOf("Form1.frx"), UriOf("Form2.frx"))], CancellationToken.None);
        await _sut.CreatedAsync([UriOf("Form3.frx")], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Form2.frx" }, _project.ProjectInfo.OtherFiles.Select(file => file.RelativeUri).ToArray());
    }

    [TestMethod]
    [DataRow("Form1.frx", "Kept.txt,sub/Gone.txt;empty,sub", DisplayName = "a .frx it lists: the entry is removed")]
    [DataRow("sub", "Form1.frx,Kept.txt;empty", DisplayName = "a folder, with what it holds")]
    [DataRow("empty", "Form1.frx,Kept.txt,sub/Gone.txt;sub", DisplayName = "a folder that holds nothing it lists")]
    [DataRow("Other.frx", null, DisplayName = "a .frx it does not list: nothing is written")]
    [DataRow(".|Form1.frx", null, DisplayName = "the project's own folder, with a file it lists: nothing is written")]
    public async Task AFileDeleted_IsNoLongerListedByAnotherProject(string deleted, string? written)
    {
        var second = Path.Combine(Path.GetTempPath(), "rdcore-fileops-second");
        var projects = Substitute.For<IWorkspaceProjects>();
        projects.Folders.Returns(new WorkspaceFolders([Root, second]));
        projects.Projects.Returns([
            new WorkspaceProject(Root, _project),
            new WorkspaceProject(second, new ProjectFile(second, new RDCoreProject
            {
                Name = "Second",
                OtherFiles = [new RDCoreFile { RelativeUri = "Form1.frx" }, new RDCoreFile { RelativeUri = "Kept.txt" }, new RDCoreFile { RelativeUri = "sub/Gone.txt" }],
                Folders = ["empty", "sub"],
            })),
        ]);
        var writer = Substitute.For<IProjectFileWriter>();
        var saved = new List<ProjectFile>();
        writer.SaveAsync(Arg.Do<ProjectFile>(saved.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var sut = new WorkspaceFileOperationService(_reload, Substitute.For<IProjectFileService>(), _files.Path, _files.File, _files.Directory,
            () => SupportedLanguages.RDVBA, projects, writer, Substitute.For<IWorkspaceDocumentService>(),
            Substitute.For<RDCore.LanguageServer.Workspace.States.IDocumentStateProvider>(), NullLogger<WorkspaceFileOperationService>.Instance);

        await sut.DeletedAsync([.. deleted.Split('|').Select(path => new Uri(Path.GetFullPath(Path.Combine(second, path))))], CancellationToken.None);

        Assert.AreEqual(written, saved.Count == 0
            ? null
            : $"{string.Join(",", saved.Single().ProjectInfo.OtherFiles.Select(file => file.RelativeUri))};{string.Join(",", saved.Single().ProjectInfo.Folders)}");
    }

    private void ListForm(string form, params string[] otherFiles) => _project = _project with
    {
        ProjectInfo = _project.ProjectInfo with
        {
            Modules = [.. _project.ProjectInfo.Modules, Module(form)], OtherFiles = [.. otherFiles.Select(file => new RDCoreFile { RelativeUri = file })],
        },
    };

    private string[] OtherFiles => [.. _project.ProjectInfo.OtherFiles.Select(file => file.RelativeUri)];

    // as the rename of a UserForm's control replaces its .frx.
    [TestMethod]
    [DataRow("Form1.frx", DisplayName = "the project lists the .frx")]
    [DataRow("", DisplayName = "it does not")]
    public async Task ACompanionFileSetAside_AndTheOneInItsPlace_LeaveItsEntryAsItWas(string listed)
    {
        ListForm("Form1.frm", listed.Split(',', StringSplitOptions.RemoveEmptyEntries));

        await _sut.RenamedAsync([(UriOf("Form1.frx"), UriOf($"Form1.frx.{new string('a', 32)}.bak"))], CancellationToken.None);
        await _sut.RenamedAsync([(UriOf($"Form1.frx.{new string('b', 32)}.new"), UriOf("Form1.frx"))], CancellationToken.None);

        Assert.AreEqual(listed, string.Join(",", OtherFiles));
    }

    // what a client says of a port to RDForms, then of its undo: the project file is the one before.
    [TestMethod]
    [DataRow("Art.txt,Board.frx,README.md", DisplayName = "the project lists the .frx")]
    [DataRow("Art.txt,README.md", DisplayName = "it does not")]
    public async Task APortThatIsUndone_LeavesTheProjectFileAsItWas(string otherFiles)
    {
        ListForm("Board.frm", otherFiles.Split(','));
        var before = await ProjectFileTextAsync();

        await _sut.RenamedAsync([(UriOf("Board.frm"), UriOf("Board.rdform"))], CancellationToken.None);
        await _sut.CreatedAsync([UriOf("Board.xaml")], CancellationToken.None);
        await _sut.DeletedAsync([UriOf("Board.frx")], CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "Art.txt", "README.md" }, OtherFiles, "the port");
        CollectionAssert.Contains(Modules, "Board.rdform");

        await _sut.CreatedAsync([UriOf("Board.frx")], CancellationToken.None);
        await _sut.DeletedAsync([UriOf("Board.xaml")], CancellationToken.None);
        await _sut.RenamedAsync([(UriOf("Board.rdform"), UriOf("Board.frm"))], CancellationToken.None);

        Assert.AreEqual(before, await ProjectFileTextAsync());
    }

    private async Task<string> ProjectFileTextAsync()
    {
        await new ProjectFileWriter(_files).SaveAsync(_project);
        return _files.File.ReadAllText(Path.Combine(Root, ProjectFile.FileName));
    }

    // a file the service did not see deleted, as after the server started again.
    [TestMethod]
    [DataRow("Board.frm", "Board.frx", true, DisplayName = "the .frx of a form")]
    [DataRow("Board.rdform", "Board.frx", true, DisplayName = "the .frx of a form whose port is being undone")]
    [DataRow("Board.bas", "Board.frx", false, DisplayName = "a .frx with the name of a module that is no form")]
    [DataRow("Board.rdform", "Board.xaml", false, DisplayName = "the .xaml of a port")]
    public async Task ACreatedCompanionFile_IsListed_WhenItIsTheFrxOfAFormOfTheProject(string module, string created, bool listed)
    {
        ListForm(module);

        await _sut.CreatedAsync([UriOf(created)], CancellationToken.None);

        CollectionAssert.AreEqual(listed ? new[] { created } : [], OtherFiles);
    }

    [TestMethod]
    public async Task TheOperations_AreMadeInTheOrderTheClientMadeThem()
    {
        Write("New.bas", "New");

        var created = _sut.CreatedAsync([UriOf("New.bas")], CancellationToken.None);
        var renamed = _sut.RenamedAsync([(UriOf("New.bas"), UriOf("src/Renamed.bas"))], CancellationToken.None);
        await Task.WhenAll(created, renamed);

        CollectionAssert.AreEqual(new[] { "A.bas", "src/B.cls", "src/Sheet1.doccls", "src/Renamed.bas" }, Modules);
    }
}
