using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Runtime.Composer;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Workspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc port</c> ports the forms of a project on disk: each one whole, its files and its entry in the project files that list it, or not at all.
/// </summary>
[TestClass]
public sealed class PortCommandTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-cli-port");

    // the command loads the project again for each form, and the second load reads the first one's .rdform: `rdc` registers the reader at start.
    [ClassInitialize]
    public static void RegisterTheFormReader(TestContext _) => FormDesigner.Register(RDCore.Forms.Xaml.FormXamlDocumentReader.Instance);

    private static string Form(string name, string statement = "Caption = \"x\"") => string.Join("\r\n",
    [
        "VERSION 5.00",
        $"Begin VB.Form {name} ",
        $"   Caption         =   \"{name}\"",
        "   Begin VB.CommandButton cmdOK ",
        "      Caption         =   \"OK\"",
        "   End",
        "End",
        $"Attribute VB_Name = \"{name}\"",
        "Attribute VB_PredeclaredId = True",
        "Private Sub cmdOK_Click()",
        $"    {statement}",
        "End Sub",
        string.Empty,
    ]);

    private static string Project(string modules, string otherFiles = "") => $$"""
        { "Version": "1.3", "ProjectInfo": { "Name": "Boats", "Modules": [ {{modules}} ], "References": [ "VB" ], "OtherFiles": [ {{otherFiles}} ] } }
        """;

    private static MockFileSystem Files(params (string Path, string Text)[] files) => AddTo(new MockFileSystem(), files);

    private static T AddTo<T>(T fileSystem, params (string Path, string Text)[] files) where T : MockFileSystem
    {
        foreach (var (path, text) in files)
        {
            fileSystem.AddFile(Path.Combine(Root, path), new MockFileData(text));
        }

        return fileSystem;
    }

    private static async Task<(int ExitCode, string[] Errors)> PortAsync(MockFileSystem fileSystem, string path, IProjectFileWriter? projectWriter = null)
    {
        var errors = new List<string>();
        var writer = Substitute.For<IConsoleMessageWriter>();
        writer.When(each => each.WriteMessage(Arg.Any<ConsoleMessageBuilder>())).Do(call =>
        {
            var message = call.Arg<ConsoleMessageBuilder>();
            if (message.Kind == MessageKind.Error)
            {
                errors.Add(string.Concat(message.Parts.OfType<ConsoleMessageBodyPart>().Select(part => part.Body)));
            }
        });
        var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            ShippedLibrariesTests.Platform);
        var sut = new PortCommand(writer, fileSystem, TestProjectFileLoader.Of(fileSystem), projectWriter ?? new ProjectFileWriter(fileSystem), runner);
        return (await sut.ExecuteAsync([Path.Combine(Root, path)], CancellationToken.None), [.. errors]);
    }

    private static string[] FilesOf(MockFileSystem fileSystem)
        => [.. fileSystem.AllFiles.Select(file => Path.GetRelativePath(Root, file).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private static async Task<string[]> ModulesAsync(MockFileSystem fileSystem, string folder = "")
        => [.. (await TestProjectFileLoader.Of(fileSystem).LoadAsync(Path.Combine(Root, folder))).ProjectInfo.Modules.Select(module => module.RelativeUri)];

    [TestMethod]
    public async Task AForm_InAFolderOfAProject_IsPorted_AndTheProjectListsItWhereItWas()
    {
        var fileSystem = Files((".rdproj", Project("\"Forms/Intrinsics.frm\", \"Main.bas\"", "\"Forms/Intrinsics.frx\", \"README.md\"")),
            ("Main.bas", "Attribute VB_Name = \"Main\"\r\n"));
        fileSystem.AddFile(Path.Combine(Root, "Forms/Intrinsics.frm"), new MockFileData(UnattendedRunTests.Fixture("Intrinsics.frm")));
        fileSystem.AddFile(Path.Combine(Root, "Forms/Intrinsics.frx"), new MockFileData(UnattendedRunTests.Fixture("Intrinsics.frx")));

        var (exitCode, errors) = await PortAsync(fileSystem, "Forms/Intrinsics.frm");

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        CollectionAssert.AreEqual(new[] { ".rdproj", "Forms/Intrinsics.rdform", "Forms/Intrinsics.xaml", "Main.bas" }, FilesOf(fileSystem));
        CollectionAssert.AreEqual(new[] { "Forms/Intrinsics.rdform", "Main.bas" }, await ModulesAsync(fileSystem));
        var project = (await TestProjectFileLoader.Of(fileSystem).LoadAsync(Root)).ProjectInfo;
        CollectionAssert.AreEqual(new[] { "README.md" }, project.OtherFiles.Select(file => file.RelativeUri).ToArray());
        var loaded = await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), Root);
        CollectionAssert.AreEqual(new[] { "Intrinsics", "Main" }, loaded.Modules.Select(module => module.Name).ToArray());
    }

    [TestMethod]
    public async Task AFoldersForms_ArePorted_ExceptTheOneThatIsRefused_AndThoseOutsideIt()
    {
        var fileSystem = Files((".rdproj", Project("\"Forms/Board.frm\", \"Forms/Moved.frm\", \"Forms/Options.frm\", \"Outside.frm\"")),
            ("Forms/Board.frm", Form("Board")), ("Forms/Moved.frm", Form("Moved", "cmdOK.Left = 5").Replace("   Caption         =   \"Moved\"", "   ScaleMode       =   3")), ("Forms/Options.frm", Form("Options")),
            ("Outside.frm", Form("Outside")));

        var (exitCode, errors) = await PortAsync(fileSystem, "Forms");

        Assert.AreEqual(1, exitCode);
        Assert.HasCount(1, errors, string.Join(" || ", errors));
        StringAssert.Contains(errors[0], "Moved.frm 11 (Left)");
        CollectionAssert.AreEqual(new[] { "Forms/Board.rdform", "Forms/Moved.frm", "Forms/Options.rdform", "Outside.frm" }, await ModulesAsync(fileSystem));
        CollectionAssert.AreEqual(
            new[] { ".rdproj", "Forms/Board.rdform", "Forms/Board.xaml", "Forms/Moved.frm", "Forms/Options.rdform", "Forms/Options.xaml", "Outside.frm" },
            FilesOf(fileSystem));
    }

    [TestMethod]
    public async Task AFormWhoseFilesCannotBeWritten_IsLeftAsItWas_WithItsProject()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\"")), ("Board.frm", Form("Board")));
        var before = fileSystem.AllFiles.ToDictionary(file => file, fileSystem.File.ReadAllText);
        // another program writes a Board.xaml after the port looked for one.
        var writer = Substitute.For<IProjectFileWriter>();
        writer.SaveAsync(Arg.Any<ProjectFile>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await new ProjectFileWriter(fileSystem).SaveAsync(call.Arg<ProjectFile>());
            fileSystem.AddFile(Path.Combine(Root, "Board.xaml"), new MockFileData("theirs"));
        });

        var (exitCode, errors) = await PortAsync(fileSystem, "Board.frm", writer);

        Assert.AreEqual(1, exitCode);
        Assert.HasCount(1, errors);
        foreach (var (file, text) in before)
        {
            Assert.AreEqual(text, fileSystem.File.ReadAllText(file), file);
        }

        CollectionAssert.AreEqual(new[] { ".rdproj", "Board.frm", "Board.xaml" }, FilesOf(fileSystem));
        Assert.AreEqual("theirs", fileSystem.File.ReadAllText(Path.Combine(Root, "Board.xaml")));
    }

    // a form's port rewrites the code of another that places its controls, and then that one is ported, from the code as it was rewritten.
    [TestMethod]
    public async Task AFormThatPlacesAnothersControls_IsPortedAfterIt_FromItsRewrittenCode()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"Options.frm\"")), ("Board.frm", Form("Board")),
            ("Options.frm", Form("Options", "Board.cmdOK.Left = cmdOK.Width")));

        var (exitCode, errors) = await PortAsync(fileSystem, string.Empty);

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        StringAssert.Contains(fileSystem.File.ReadAllText(Path.Combine(Root, "Options.rdform")), "    Board.cmdOK.Left = CSng(cmdOK.Width * 15) / 15\r\n");
    }

    // the .vbp lists the .frm, so the project is written to a .rdproj, as its first change in an editor writes it.
    [TestMethod]
    [DataRow("Forms/Board.frm", DisplayName = "the form")]
    [DataRow("Boats.vbp", DisplayName = "the project file")]
    public async Task AFormOfAVisualBasic6Project_IsPorted_AndTheProjectHasAProjectFile(string path)
    {
        const string vbp = "Type=Exe\r\nForm=Forms\\Board.frm\r\nName=\"Boats\"\r\n";
        var fileSystem = Files(("Boats.vbp", vbp), ("Forms/Board.frm", Form("Board")));

        var (exitCode, errors) = await PortAsync(fileSystem, path);

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        CollectionAssert.AreEqual(new[] { "Forms/Board.rdform" }, await ModulesAsync(fileSystem));
        Assert.AreEqual(SupportedLanguages.VB6, SupportedLanguages.OfProject((await TestProjectFileLoader.Of(fileSystem).LoadAsync(Root)).ProjectInfo));
        Assert.AreEqual(vbp, fileSystem.File.ReadAllText(Path.Combine(Root, "Boats.vbp")));
    }

    [TestMethod]
    public async Task AFormThatAnotherProjectOfTheWorkspaceLists_IsPortedInBoth()
    {
        var fileSystem = Files((".rdworkspace", """{ "Folders": [ "One", "Two" ] }"""), ("One/.rdproj", Project("\"Board.frm\"")),
            ("One/Board.frm", Form("Board")), ("Two/.rdproj", Project("\"../One/Board.frm\"")));

        var (exitCode, errors) = await PortAsync(fileSystem, "One/Board.frm");

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        CollectionAssert.AreEqual(new[] { "Board.rdform" }, await ModulesAsync(fileSystem, "One"));
        CollectionAssert.AreEqual(new[] { "../One/Board.rdform" }, await ModulesAsync(fileSystem, "Two"));
    }

    [TestMethod]
    [DataRow("Nothing.frm", DisplayName = "no such file")]
    [DataRow("Code", DisplayName = "a folder with no form")]
    [DataRow("Loose.frm", DisplayName = "a form the project does not list")]
    [DataRow("Code/Main.bas", DisplayName = "a module that is no form")]
    public async Task WhatIsNoFormOfTheProject_IsRefused_AndNothingChanges(string path)
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"Code/Main.bas\"")), ("Board.frm", Form("Board")), ("Loose.frm", Form("Loose")),
            ("Code/Main.bas", "Attribute VB_Name = \"Main\"\r\n"));
        var before = FilesOf(fileSystem);

        var (exitCode, errors) = await PortAsync(fileSystem, path);

        Assert.AreEqual(1, exitCode);
        Assert.HasCount(1, errors);
        CollectionAssert.AreEqual(before, FilesOf(fileSystem));
    }

    // the form or the project the user names, and the two files the port of a form writes.
    [TestMethod]
    [DataRow("Board.frm", "Board.frm")]
    [DataRow("Boats.vbp", "Boats.vbp")]
    [DataRow("Board.rdform", "Board.frm", DisplayName = "the form it writes")]
    [DataRow("Board.xaml", "Board.frm", DisplayName = "the document it writes")]
    public async Task AFileThatIsALinkToAnotherMachine_IsNotFollowed_AndNothingIsPorted(string link, string given)
    {
        var fileSystem = AddTo(new GuardedFileSystem((Path.Combine(Root, link), @"\\host.example\share\Linked")),
            ("Boats.vbp", "Name=\"Boats\"\r\nForm=Board.frm\r\n"), ("Board.frm", Form("Board")));
        var before = FilesOf(fileSystem);
        fileSystem.StartNoting();

        var (exitCode, errors) = await PortAsync(fileSystem, given);

        Assert.AreEqual(1, exitCode);
        StringAssert.Contains(errors.Single(), link);
        CollectionAssert.AreEqual(before, FilesOf(fileSystem));
        fileSystem.AssertNothingLeft();
    }

    // two modules of one name are none (MS-VBAL §4.2): what uses the form cannot be told.
    [TestMethod]
    public async Task AProjectWithAModuleThatIsRefused_PortsNothing_AndSaysWhy()
    {
        var fileSystem = Files((".rdproj", Project("\"Board.frm\", \"A.bas\", \"B.bas\"")), ("Board.frm", Form("Board")),
            ("A.bas", "Attribute VB_Name = \"Main\"\r\n"), ("B.bas", "Attribute VB_Name = \"Main\"\r\n"));
        var before = FilesOf(fileSystem);

        var (exitCode, errors) = await PortAsync(fileSystem, "Board.frm");

        Assert.AreEqual(1, exitCode);
        Assert.IsNotEmpty(errors);
        StringAssert.StartsWith(errors[0], "Main:");
        CollectionAssert.AreEqual(before, FilesOf(fileSystem));
    }
}
