using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A <c>.rdproj</c> the reader cannot read is an error on the file itself, with the reader's reason and place (RDC31003), and each module of the workspace
/// says why its findings are of a module alone; the file, once read, has neither.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.2.3 ProjectFile")]
public sealed class ProjectFileUnreadableTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-unreadable");
    private static readonly string ProjectFilePath = Path.Combine(Root, ProjectFile.FileName);

    private const string Readable = """{ "ProjectInfo": { "Name": "Mvvm", "References": [ { "Name": "MSForms" } ] } }""";

    // a project file whose references are written as their names alone, which the format 1.3 this reader reads has as objects (RD-VBAL §2.2.3.2); its
    // modules written as their paths are the format's.
    private const string MvvmShape = """
        {
          "Version": "1.3",
          "ProjectInfo": {
            "Name": "MVVM",
            "References": ["MSForms", "stdole"],
            "Modules": ["src/AppContext.cls", "src/Example.bas"]
          }
        }
        """;

    private static (ProjectFileService Files, MockFileSystem Fs) Service(string text)
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData> { [ProjectFilePath] = new MockFileData(text) });
        var files = new ProjectFileService(NullLogger<ProjectFileService>.Instance, fs.Path, fs.File, TestProjectFileLoader.Of(fs),
            () => SupportedLanguages.RDVBA);
        return (files, fs);
    }

    private static ProjectFileDiagnostics DiagnosticsOf(IProjectFileService files)
    {
        var projects = Substitute.For<IWorkspaceProjects>();
        projects.Projects.Returns([]);
        return new ProjectFileDiagnostics(projects, Substitute.For<IDiagnosticsPublisher>(), projectFile: files);
    }

    private static async Task<UnreadableProjectFile> UnreadableAsync(ProjectFileService files)
    {
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => files.LoadAsync(Root));
        return files.Unreadable ?? throw new AssertFailedException("the load failed, and the project file was not said unreadable");
    }

    // each file gives the diagnostic on the .rdproj, with the reader's reason. The first is unreadable to a reader of the format 1.3, which has a reference
    // as an object only.
    [TestMethod]
    [DataRow(MvvmShape, DisplayName = "references written as their names alone")]
    [DataRow("""{ "ProjectInfo": { "Name": "A", "References": [ 42 ] } }""", DisplayName = "a reference written as a number")]
    [DataRow("""{ "ProjectInfo": { "Name": "A", "Modules": [ 42 ] } }""", DisplayName = "a module written as a number")]
    [DataRow("{ \"ProjectInfo\": { \"Name\": \"A\"\r\n", DisplayName = "invalid JSON: an object never closed")]
    [DataRow("null", DisplayName = "JSON that is no project file")]
    public async Task AnUnreadableProjectFile_IsAnErrorOnTheFile_WithTheReadersReason(string text)
    {
        var (files, _) = Service(text);
        var unreadable = await UnreadableAsync(files);

        var reports = await DiagnosticsOf(files).CurrentAsync(CancellationToken.None);

        var (uri, diagnostics) = reports.Single();
        Assert.AreEqual(DocumentUri.FromFileSystemPath(ProjectFilePath), uri);
        var diagnostic = diagnostics.Single();
        Assert.AreEqual("RDC31003", diagnostic.Code?.String);
        Assert.AreEqual(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.IsFalse(string.IsNullOrWhiteSpace(unreadable.Reason));
        StringAssert.Contains(diagnostic.Message, unreadable.Reason);
    }

    // the reader says where it stopped, in lines and columns counted from 1: the diagnostic is there, counted from 0.
    [TestMethod]
    public async Task AnUnreadableProjectFile_IsAtThePlaceTheReaderStopped()
    {
        var (files, _) = Service("{\r\n  \"ProjectInfo\": {\r\n    \"Name\": \"A\",\r\n    \"References\": [ 42 ]\r\n  }\r\n}");
        await UnreadableAsync(files);

        var diagnostic = (await DiagnosticsOf(files).CurrentAsync(CancellationToken.None)).Single().Diagnostics.Single();

        Assert.AreEqual(3, diagnostic.Range.Start.Line, "the line of the member the reader stopped at, counted from 0");
        Assert.AreEqual(diagnostic.Range.Start, diagnostic.Range.End);
    }

    [TestMethod]
    public async Task AReadableProjectFile_HasNoDiagnostic()
    {
        var (files, _) = Service(Readable);
        await files.LoadAsync(Root);

        Assert.IsNull(files.Unreadable);
        Assert.IsEmpty(await DiagnosticsOf(files).CurrentAsync(CancellationToken.None));
    }

    // fixed in place, the file is read by the next load (the workspace's reload on the change), and says nothing more of it.
    [TestMethod]
    public async Task AProjectFileThatIsFixed_ClearsTheDiagnostic_OnTheNextLoad()
    {
        var (files, fs) = Service(Readable);
        await files.LoadAsync(Root);
        var diagnostics = DiagnosticsOf(files);
        fs.File.WriteAllText(ProjectFilePath, MvvmShape);
        await UnreadableAsync(files);
        Assert.HasCount(1, await diagnostics.CurrentAsync(CancellationToken.None));

        fs.File.WriteAllText(ProjectFilePath, Readable);
        await files.LoadAsync(Root);

        Assert.IsNull(files.Unreadable);
        Assert.IsEmpty(await diagnostics.CurrentAsync(CancellationToken.None));
    }

    // the project a load found unreadable is the project the workspace had: what a file read before that gave stays what it was.
    [TestMethod]
    public async Task AProjectFileThatCannotBeReadAnyMore_LeavesTheProjectAsItWas()
    {
        var (files, fs) = Service(Readable);
        await files.LoadAsync(Root);
        fs.File.WriteAllText(ProjectFilePath, "not json");

        await UnreadableAsync(files);

        Assert.AreEqual("Mvvm", files.Project.ProjectInfo.Name);
    }

    // a module of a workspace with no project is analyzed alone: what it finds of other modules is not found, and the module says so, with the reason.
    [TestMethod]
    public async Task EachModule_SaysWhyItIsAnalyzedAlone_WhileTheProjectFileCannotBeRead()
    {
        var (files, fs) = Service(MvvmShape);
        var unreadable = await UnreadableAsync(files);
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.Extensions.Returns([]);
        var document = new WorkspaceDocument("src/Example.bas", Root, "Option Explicit\r\n", 1);
        var uri = document.Id.Uri.ToUri();
        var parse = new ModuleParser().Parse(uri, document.Text);
        documents.TryGetDocument(uri, out Arg.Any<WorkspaceDocument>()).Returns(call => { call[1] = document; return true; });
        parsing.TryGetCached(uri, out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = parse; return true; });
        var sut = new DocumentDiagnosticsService(documents, parsing, orchestration, Substitute.For<ISymbolSyncService>(), new WorkspaceRefresh(TimeSpan.Zero),
            NullLogger<DocumentDiagnosticsService>.Instance, projectFile: files);

        var told = await sut.GetPhaseAsync(uri, AnalysisPhase.Static, CancellationToken.None);
        var found = told.Diagnostics.Single(diagnostic => diagnostic.Code?.String == "RDC31003");

        Assert.AreEqual(DiagnosticSeverity.Warning, found.Severity);
        StringAssert.Contains(found.Message, unreadable.Reason);

        fs.File.WriteAllText(ProjectFilePath, Readable);
        await files.LoadAsync(Root);
        var fixedAt = await sut.GetPhaseAsync(uri, AnalysisPhase.Static, CancellationToken.None);
        Assert.IsFalse(fixedAt.Diagnostics.Any(diagnostic => diagnostic.Code?.String == "RDC31003"));
    }
}
