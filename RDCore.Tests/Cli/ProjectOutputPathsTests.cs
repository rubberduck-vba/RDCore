using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Build;
using RDCore.CLI.App.Commands;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Tests.Workspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// What <c>rdc build</c> and <c>rdc compose</c> write of a project stays in the project's folder, on this machine: a project whose name is no file name
/// (<see cref="ProjectFilePaths.NamesAFile"/>) and an output folder that leads to another machine are refused, before the file system is asked anything with
/// either. What the user names is the user's choice.
/// </summary>
[TestClass]
public sealed class ProjectOutputPathsTests
{
    private const string Build = "build";
    private const string Compose = "compose";
    private const string Elsewhere = @"\\host.example\share\Linked";
    private const string Here = "../Linked";
    private const string BuildFolder = "bin/Debug/win-x64";
    private const string ComposeFolder = "bin/Debug";

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-output-paths", "App");
    private static readonly string Runtime = Path.Combine(Path.GetTempPath(), "rdcore-output-paths", "rdc");
    private static readonly string Named = Path.Combine(Path.GetTempPath(), "rdcore-output-paths", "named");

    // a project of one module, in a .rdproj or a .vbp; existing are files an earlier build left, and one path of the project is a link.
    private static GuardedFileSystem Files(string name, string? link = null, string target = Elsewhere, bool vbp = false, params string[] existing)
    {
        var files = link is null ? new GuardedFileSystem() : new GuardedFileSystem((Path.Combine(Root, link), target));
        files.AddFile(Path.Combine(Root, "Main.bas"), new("Attribute VB_Name = \"Main\"\r\nPublic Sub Main()\r\nEnd Sub\r\n"));
        files.AddFile(Path.Combine(Root, vbp ? "App.vbp" : ProjectFile.FileName), vbp
            ? new($"Name=\"{name}\"\r\nModule=Main; Main.bas\r\n")
            : LanguageServer.WorkspaceFoldersLoadTests.ProjectImportedFrom(Root, name, null, "Main.bas"));
        files.AddDirectory(Runtime);
        foreach (var file in existing)
        {
            files.AddFile(Path.Combine(Root, file), new("left"));
        }

        files.StartNoting();
        return files;
    }

    private static async Task<(int ExitCode, string[] Errors)> WriteAsync(string command, GuardedFileSystem files, params string[] options)
    {
        var errors = new List<string>();
        var writer = Substitute.For<IConsoleMessageWriter>();
        writer.When(each => each.WriteMessage(Arg.Any<ConsoleMessageBuilder>())).Do(call =>
        {
            if (call.Arg<ConsoleMessageBuilder>() is { Kind: MessageKind.Error } message)
            {
                errors.Add(message.Body);
            }
        });
        var libraries = new DirectoryLibrarySource(files, string.Empty);
        var runner = new BenchRunner(
            RuntimeEnvironmentProfile.Default, files, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance, libraries);
        var exitCode = command == Build
            ? await new BuildCommand(writer, files, TestProjectFileLoader.Of(files), runner, Options.Create(new AppOptions()), ProbeLibrary.None(),
                PlatformEnvironment.Default, Options.Create(new SdkAppOptions()), new ProgramOutput(files, Runtime), _ => null)
                .ExecuteAsync([Root, "--runtime", "win-x64", .. options], CancellationToken.None)
            : await new ComposeCommand(writer, files, runner, libraries, NullLoggerFactory.Instance, ProbeLibrary.None())
                .ExecuteAsync([Root, .. options], CancellationToken.None);
        return (exitCode, [.. errors]);
    }

    private static string FileOf(string command, string name)
        => Path.Combine(Root, command == Build ? $"{BuildFolder}/{name}.dll" : $"{ComposeFolder}/{name}.rdcomposition");

    [TestMethod]
    [DataRow(Build, @"\\host.example\share\App", false)]
    [DataRow(Build, @"\\host.example\share\App", true, DisplayName = "build, the name a .vbp gives")]
    [DataRow(Build, "//host.example/share/App", false)]
    [DataRow(Build, @"..\App", false)]
    [DataRow(Build, "NUL", false)]
    [DataRow(Compose, @"\\host.example\share\App", false)]
    [DataRow(Compose, @"\\host.example\share\App", true, DisplayName = "compose, the name a .vbp gives")]
    [DataRow(Compose, "//host.example/share/App", false)]
    [DataRow(Compose, @"..\App", false)]
    [DataRow(Compose, "NUL", false)]
    public async Task AProjectWhoseNameIsNoFileName_IsNotWritten_AndIsNamed(string command, string name, bool vbp)
    {
        var files = Files(name, vbp: vbp);
        var before = files.AllFiles.ToArray();

        var (exitCode, errors) = await WriteAsync(command, files);

        files.AssertNothingLeft();
        Assert.AreEqual(1, exitCode);
        Assert.AreEqual(ProgramOutput.RefusalOfName(name, command == Build ? "--name" : "--output"), errors.Single());
        CollectionAssert.AreEquivalent(before, files.AllFiles.ToArray());
    }

    [TestMethod]
    [DataRow(Build, "Gestion des \u00E9t\u00E9s - 2.0")]
    [DataRow(Compose, "Gestion des \u00E9t\u00E9s - 2.0")]
    public async Task AProjectOfAnOrdinaryName_IsWrittenUnderIt(string command, string name)
    {
        var files = Files(name);

        var (exitCode, errors) = await WriteAsync(command, files);

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        Assert.IsTrue(files.File.Exists(FileOf(command, name)), string.Join("; ", files.AllFiles));
    }

    // the name a project is given is no path when the user gives another.
    [TestMethod]
    [DataRow(Build, "--name", "Mine")]
    [DataRow(Compose, "--output", "Mine.rdcomposition")]
    public async Task AProjectWhoseNameIsNoFileName_IsWrittenUnderTheNameTheUserGives(string command, string option, string given)
    {
        var files = Files(@"\\host.example\share\App");

        var (exitCode, errors) = await WriteAsync(command, files, option, command == Build ? given : Path.Combine(Named, given));

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        files.AssertNothingLeft();
    }

    // the folder may come with the project, whole or in part, as a build of it left it.
    [TestMethod]
    [DataRow(Build, "bin", null)]
    [DataRow(Build, BuildFolder, null)]
    [DataRow(Build, BuildFolder + "/App.dll", BuildFolder + "/App.dll", DisplayName = "build, a file it writes")]
    [DataRow(Build, BuildFolder + "/Symbols", BuildFolder + "/Symbols/VB.json", DisplayName = "build, a folder it writes in")]
    [DataRow(Build, BuildFolder + "/fr/App.resources.dll", BuildFolder + "/fr/App.resources.dll", DisplayName = "build, a file in a folder it writes in")]
    [DataRow(Compose, "bin", null)]
    [DataRow(Compose, ComposeFolder, null)]
    [DataRow(Compose, ComposeFolder + "/App.rdcomposition", ComposeFolder + "/App.rdcomposition", DisplayName = "compose, the file it writes")]
    [DataRow(Compose, ComposeFolder + "/Symbols/VB.json", ComposeFolder + "/Symbols/VB.json", DisplayName = "compose, a file in a folder it writes in")]
    public async Task AnOutputFolderThatLeadsToAnotherMachine_IsNotWritten_AndTheLinkIsNamed(string command, string link, string? existing)
    {
        string[] left = existing is null ? [] : [existing];
        var files = Files("App", link, existing: left);
        var before = files.AllFiles.ToArray();

        var (exitCode, errors) = await WriteAsync(command, files);

        files.AssertNothingLeft();
        Assert.AreEqual(1, exitCode);
        StringAssert.Contains(errors.Single(), Path.GetFileName(link));
        CollectionAssert.AreEquivalent(before, files.AllFiles.ToArray());

        files = Files("App", link, Here, existing: left);
        (exitCode, errors) = await WriteAsync(command, files);
        Assert.AreEqual(0, exitCode, $"a link on this machine: {string.Join("; ", errors)}");
    }

    [TestMethod]
    [DataRow(Build, BuildFolder)]
    [DataRow(Compose, ComposeFolder)]
    public async Task AFolderTheUserNames_IsWritten_WhateverTheProjectsOwnLeadsTo(string command, string link)
    {
        var files = Files("App", link);

        var (exitCode, errors) = await WriteAsync(command, files, "--output", command == Build ? Named : Path.Combine(Named, "App.rdcomposition"));

        Assert.AreEqual(0, exitCode, string.Join("; ", errors));
        files.AssertNothingLeft();
    }

    [TestMethod]
    [DataRow("Output_NameIsNoFileName")]
    [DataRow("Output_LeavesTheMachine")]
    public void EachRefusal_IsTranslated_AndNamesWhatItIsAbout(string name)
    {
        var english = Resources.ResourceManager.GetString(name, CultureInfo.InvariantCulture)!;
        var french = Resources.ResourceManager.GetString(name, CultureInfo.GetCultureInfo("fr"))!;

        Assert.AreNotEqual(english, french);
        foreach (var item in new[] { "{0}", "{1}" })
        {
            StringAssert.Contains(english, item);
            StringAssert.Contains(french, item);
        }
    }
}
