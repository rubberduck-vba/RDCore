using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A library the <c>.rdproj</c> references that cannot be loaded is a warning on the text of its reference (RDC31004), with the quick fixes that use a
/// library of a near name and that remove the reference.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.6.4 Rubberduck Core Diagnostics")]
public sealed class ProjectReferenceNotLoadedTests
{
    private const string Code = "RDC31004";
    private const string ScriptingGuid = "420B2830-E718-11CF-893D-00A0C9054228";

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdc31004");
    private static readonly string Symbols = Path.Combine(Path.GetTempPath(), "rdc31004-symbols");
    private static readonly string ProjectFilePath = Path.Combine(Root, ProjectFile.FileName);

    private static string TextOf(string references)
        => $"{{\r\n  \"Version\": \"1.4\",\r\n  \"ProjectInfo\": {{\r\n    \"Name\": \"Book1\",\r\n    \"References\": {references}\r\n  }}\r\n}}\r\n";

    private static RDCoreReference Reference(string name) => new() { Name = name };

    private sealed record Setup(ProjectFileDiagnostics Diagnostics, ILibrarySource Source, ProjectFile Project, string Text, ReferencedLibraryService Libraries);

    // the project file the workspace has, the text of it on the (in memory) disk, and the libraries the platform has: Scripting and Excel.
    private static Setup Of(string references, RDCoreReference[] model, bool synthesized = false, IDisabledDiagnostics? disabled = null, bool writeFile = true, bool main = true, string? unreadable = null, ILogger<ReferencedLibraryService>? logger = null)
    {
        var text = TextOf(references);
        var files = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Path.Combine(Symbols, "Scripting.json")] = new($$"""{ "formatVersion": 1, "name": "Scripting", "origin": { "guid": "{{{ScriptingGuid}}}", "version": "1.0" } }"""),
            [Path.Combine(Symbols, "Excel.json")] = new("""{ "formatVersion": 1, "name": "Excel", "origin": { "guid": "{00020813-0000-0000-C000-000000000046}", "version": "1.9" } }"""),
        });
        if (unreadable is not null)
        {
            files.AddFile(Path.Combine(Symbols, unreadable + ".json"), new MockFileData("{ this is not a library description"));
        }

        if (writeFile)
        {
            files.AddFile(ProjectFilePath, new MockFileData(text));
        }

        var project = new ProjectFile(Root, new RDCoreProject { Name = "Book1", References = model }) with { IsSynthesized = synthesized };
        var current = Substitute.For<IProjectFileService>();
        current.Project.Returns(main ? project : new ProjectFile(Path.Combine(Path.GetTempPath(), "another"), new RDCoreProject { Name = "Another" }));
        var source = new DirectoryLibrarySource(files, Symbols);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { Language = SupportedLanguages.RDVBA.Id } });
        var libraries = new ReferencedLibraryService(current, source, options, logger ?? NullLogger<ReferencedLibraryService>.Instance);
        var workspace = Substitute.For<IWorkspaceProjects>();
        workspace.Projects.Returns([new WorkspaceProject(Root, project)]);
        var publisher = Substitute.For<IDiagnosticsPublisher>();
        var diagnostics = new ProjectFileDiagnostics(workspace, publisher, disabled, projectFile: current, libraries: libraries, source: source, files: files.File);
        return new Setup(diagnostics, source, project, text, libraries);
    }

    private static async Task<List<Diagnostic>> FindingsAsync(Setup setup)
        => [.. (await setup.Diagnostics.CurrentAsync(CancellationToken.None)).SelectMany(report => report.Diagnostics).Where(diagnostic => diagnostic.Code?.String == Code)];

    // where the text writes the name, worked out of the text itself: the line, and the characters between the quotes.
    private static SourceRange WhereTheTextWrites(string text, string name)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var line = 0; line < lines.Length; line++)
        {
            var at = lines[line].IndexOf($"\"{name}\"", StringComparison.Ordinal);
            if (at >= 0)
            {
                return new SourceRange(line, at + 1, line, at + 1 + name.Length);
            }
        }

        throw new AssertFailedException($"the text does not write {name}");
    }

    private static SourceRange RangeOf(Diagnostic diagnostic)
        => new(diagnostic.Range.Start.Line, diagnostic.Range.Start.Character, diagnostic.Range.End.Line, diagnostic.Range.End.Character);

    [TestMethod]
    public async Task AReferenceThatCannotBeLoaded_IsAWarningOnItsText_AndTheLibraryThatLoadsIsNone()
    {
        var setup = Of("""["NoSuchLib", "Scripting"]""", [Reference("NoSuchLib"), Reference("Scripting")]);

        var found = (await FindingsAsync(setup)).Single();

        Assert.AreEqual(DiagnosticSeverity.Warning, found.Severity);
        Assert.AreEqual(WhereTheTextWrites(setup.Text, "NoSuchLib"), RangeOf(found));
        StringAssert.Contains(found.Message, "NoSuchLib");
        Assert.IsFalse(found.Message.Contains("Scripting", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task TheStandardLibrary_IsNoReferenceThatCannotBeLoaded()
    {
        var setup = Of("""["NoSuchLib", "VBA"]""", [Reference("NoSuchLib"), Reference("VBA")]);

        var found = (await FindingsAsync(setup)).Single();

        Assert.AreEqual(WhereTheTextWrites(setup.Text, "NoSuchLib"), RangeOf(found));
    }

    [TestMethod]
    public async Task AReferenceThatLoads_IsToldNothing()
        => Assert.IsEmpty(await FindingsAsync(Of("""["Scripting", { "Name": "Excel" }]""", [Reference("Scripting"), Reference("Excel")])));

    [TestMethod]
    public async Task AReferenceWrittenAsAnObject_IsToldOnItsName()
    {
        var setup = Of("""[{ "Name": "NoSuchLib", "Major": 2 }]""", [new RDCoreReference { Name = "NoSuchLib", Major = 2 }]);

        Assert.AreEqual(WhereTheTextWrites(setup.Text, "NoSuchLib"), RangeOf((await FindingsAsync(setup)).Single()));
    }

    [TestMethod]
    [DataRow("en", "The library 'NoSuchLib' could not be loaded (NotFound): its types are unknown to the project's code.")]
    [DataRow("fr", "La bibliothèque « NoSuchLib » n'a pu être chargée (NotFound) : ses types sont inconnus du code du projet.")]
    public async Task TheFinding_IsSaidInTheUsersLanguage_WithTheLibraryAndWhy(string culture, string expected)
    {
        var setup = Of("""["NoSuchLib"]""", [Reference("NoSuchLib")]);
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            Assert.AreEqual(expected, (await FindingsAsync(setup)).Single().Message);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [TestMethod]
    public async Task ASecondReferenceOfALibraryThatLoads_IsNotReported()
    {
        var other = new RDCoreReference { Name = "Scripting", Guid = Guid.NewGuid(), Major = 1, Minor = 0 };
        var setup = Of("""["Scripting", "Scripting"]""", [new RDCoreReference { Name = "Scripting", Guid = Guid.Parse(ScriptingGuid), Major = 1, Minor = 0 }, other]);

        Assert.IsEmpty(await FindingsAsync(setup));
    }

    [TestMethod]
    public async Task ALibraryThatIsNoEntryOfTheFile_HasNoTextToBeToldOn()
        => Assert.IsEmpty(await FindingsAsync(Of("""["Scripting"]""", [Reference("Scripting"), Reference("Imaginary")])));

    [TestMethod]
    [DataRow("synthesized", DisplayName = "a project the platform made up, with no file")]
    [DataRow("disabled", DisplayName = "a code that is disabled")]
    [DataRow("unwritten", DisplayName = "a project file that is not on disk")]
    public async Task NoFinding_IsMade_WhenThereIsNoFileToSayItOn_OrTheCodeIsDisabled(string case_)
    {
        var disabled = Substitute.For<IDisabledDiagnostics>();
        disabled.Codes.Returns(new HashSet<RDCoreDiagnosticCode> { ProjectFileDiagnostics.ProjectReferenceNotLoaded });
        var setup = Of("""["NoSuchLib"]""", [Reference("NoSuchLib")], synthesized: case_ == "synthesized", disabled: case_ == "disabled" ? disabled : null, writeFile: case_ != "unwritten");

        Assert.IsEmpty(await FindingsAsync(setup));
    }

    private static ProjectFix[] FixesOf(Diagnostic diagnostic)
    {
        var fixes = DiagnosticFixes.Of(diagnostic);
        return fixes is null ? [] : [.. (fixes.Project is { } first ? new[] { first } : []).Concat(fixes.ProjectAlternatives)];
    }

    // what the platform writes of a project, read back as a project file is read.
    private static async Task<ProjectFile> WrittenAndReadAsync(ProjectFile project)
    {
        var written = JsonSerializer.SerializeToUtf8Bytes(project.WithSchemaVersion(), new JsonSerializerOptions { WriteIndented = true });
        return await ProjectFile.ReadAsync(new MemoryStream(written), Root);
    }

    [TestMethod]
    public async Task TheQuickFixes_UseTheLibraryOfANearName_ThenRemoveTheReference_AndTheFirstIsTheOnlyOneThatIsNotAnEditToConfirm()
    {
        var setup = Of("""["Excel", "Scriptng"]""", [Reference("Excel"), Reference("Scriptng")]);

        var fixes = FixesOf((await FindingsAsync(setup)).Single());

        CollectionAssert.AreEqual(new[] { "Use Scripting", "Remove the reference to Scriptng" }, fixes.Select(fix => fix.Title).ToArray());
        CollectionAssert.AreEqual(new[] { false, true }, fixes.Select(fix => fix.ChangesBehavior).ToArray());
        Assert.AreEqual(ProjectChange.ReplaceReference("Scriptng", "Scripting"), fixes[0].Changes.Single());
        Assert.AreEqual(ProjectChange.RemoveReference("Scriptng"), fixes[1].Changes.Single());
    }

    [TestMethod]
    public async Task TheUseFix_WritesAProjectThatReads_WithTheLibraryOfTheNearNameWhereTheReferenceWas()
    {
        var setup = Of("""["Excel", "Scriptng"]""", [Reference("Excel"), Reference("Scriptng")]);
        var fix = FixesOf((await FindingsAsync(setup)).Single())[0];

        var changed = fix.ApplyTo(setup.Project, new Uri(ProjectFilePath), setup.Source, out var refused);

        Assert.IsNull(refused);
        var read = await WrittenAndReadAsync(changed!);
        CollectionAssert.AreEqual(new[] { "Excel", "Scripting" }, read.ProjectInfo.References.Select(reference => reference.Name).ToArray());
        Assert.AreEqual(Guid.Parse(ScriptingGuid), read.ProjectInfo.References[1].Guid);
    }

    [TestMethod]
    public async Task TheRemoveFix_WritesAProjectThatReads_WithoutTheReference()
    {
        var setup = Of("""["NoSuchLib", "Scripting"]""", [Reference("NoSuchLib"), Reference("Scripting")]);
        var fixes = FixesOf((await FindingsAsync(setup)).Single());

        var changed = fixes.Single().ApplyTo(setup.Project, new Uri(ProjectFilePath), setup.Source, out var refused);

        Assert.IsNull(refused);
        var read = await WrittenAndReadAsync(changed!);
        CollectionAssert.AreEqual(new[] { "Scripting" }, read.ProjectInfo.References.Select(reference => reference.Name).ToArray());
        Assert.AreEqual("Book1", read.ProjectInfo.Name);
    }

    [TestMethod]
    public async Task ALibraryThatIsFarFromTheName_IsNotOffered_AndNeitherIsOneTheProjectReferencesAlready()
    {
        var far = Of("""["Zzzzzzzzzzzz"]""", [Reference("Zzzzzzzzzzzz")]);
        var referenced = Of("""["Scripting", "Scriptng"]""", [Reference("Scripting"), Reference("Scriptng")]);

        CollectionAssert.AreEqual(new[] { "Remove the reference to Zzzzzzzzzzzz" }, FixesOf((await FindingsAsync(far)).Single()).Select(fix => fix.Title).ToArray());
        CollectionAssert.AreEqual(new[] { "Remove the reference to Scriptng" }, FixesOf((await FindingsAsync(referenced)).Single()).Select(fix => fix.Title).ToArray());
    }

    [TestMethod]
    public async Task ALibraryNotFoundByItsIdentity_IsNotOfferedItsOwnNameAsTheReplacement()
    {
        // the platform has a library of the name, of another type library than the one the reference gives: the name is not a near miss of itself.
        var setup = Of("""["Scripting"]""", [new RDCoreReference { Name = "Scripting", Guid = Guid.NewGuid(), Major = 1, Minor = 0 }]);

        var found = (await FindingsAsync(setup)).Single();

        StringAssert.Contains(found.Message, "NotFound");
        CollectionAssert.AreEqual(new[] { "Remove the reference to Scripting" }, FixesOf(found).Select(fix => fix.Title).ToArray());
    }

    [TestMethod]
    public async Task TwoReferencesThatCannotBeLoaded_AreTwoWarnings_EachOnItsOwnText()
    {
        var setup = Of("""["First", "Scripting", "Second"]""", [Reference("First"), Reference("Scripting"), Reference("Second")]);

        var found = await FindingsAsync(setup);

        CollectionAssert.AreEqual(
            new[] { WhereTheTextWrites(setup.Text, "First"), WhereTheTextWrites(setup.Text, "Second") },
            found.Select(RangeOf).Order().ToArray());
        CollectionAssert.AreEquivalent(new[] { "First", "Second" }, found.Select(diagnostic => diagnostic.Message.Split('\'')[1]).ToArray());
    }

    [TestMethod]
    public async Task TheSameNameReferencedTwice_IsOneWarning_OnTheFirstText()
    {
        var setup = Of("""["NoSuchLib", "NoSuchLib"]""", [Reference("NoSuchLib"), Reference("NoSuchLib")]);

        var found = (await FindingsAsync(setup)).Single();

        Assert.AreEqual(WhereTheTextWrites(setup.Text, "NoSuchLib"), RangeOf(found));
    }

    [TestMethod]
    [DataRow(0, DisplayName = "Use the library of the near name")]
    [DataRow(1, DisplayName = "Remove the reference")]
    public async Task TheWarning_IsGoneOnceAFixIsApplied(int fix)
    {
        var setup = Of("""["Excel", "Scriptng"]""", [Reference("Excel"), Reference("Scriptng")]);
        var fixes = FixesOf((await FindingsAsync(setup)).Single());

        var changed = fixes[fix].ApplyTo(setup.Project, new Uri(ProjectFilePath), setup.Source, out _)!;

        var references = changed.ProjectInfo.References.Select(reference => reference.Name).ToArray();
        var after = Of("[" + string.Join(", ", references.Select(name => $"\"{name}\"")) + "]", [.. changed.ProjectInfo.References]);
        CollectionAssert.AreEqual(fix == 0 ? new[] { "Excel", "Scripting" } : new[] { "Excel" }, references);
        Assert.IsEmpty(await FindingsAsync(after));
    }

    [TestMethod]
    public async Task ALibraryThatIsFoundAndCannotBeRead_IsToldWhy_AndOnlyTheRemovalIsOffered()
    {
        var setup = Of("""["Scriptng", "Broken"]""", [Reference("Scriptng"), Reference("Broken")], unreadable: "Broken");

        var found = (await FindingsAsync(setup)).Single(diagnostic => diagnostic.Message.Contains("'Broken'", StringComparison.Ordinal));

        StringAssert.EndsWith(found.Message, "(Unreadable): its types are unknown to the project's code.");
        Assert.AreEqual(WhereTheTextWrites(setup.Text, "Broken"), RangeOf(found));
        CollectionAssert.AreEqual(new[] { "Remove the reference to Broken" }, FixesOf(found).Select(fix => fix.Title).ToArray());
    }

    [TestMethod]
    public async Task TheLibrariesThatDoNotLoad_OfTheWorkspacesProject_AreLoggedOnce()
    {
        var logger = Substitute.For<ILogger<ReferencedLibraryService>>();
        var setup = Of("""["NoSuchLib"]""", [Reference("NoSuchLib")], logger: logger);
        _ = setup.Libraries.Libraries;

        _ = await FindingsAsync(setup);

        Assert.AreEqual(1, logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log)));
    }

    [TestMethod]
    public async Task TheFixes_AreOnTheProjectFileOfTheWorkspacesProject_Only()
    {
        var setup = Of("""["NoSuchLib"]""", [Reference("NoSuchLib")], main: false);

        var found = (await FindingsAsync(setup)).Single();

        Assert.IsEmpty(FixesOf(found));
        Assert.IsNull(DiagnosticFixes.Of(found));
    }
}
