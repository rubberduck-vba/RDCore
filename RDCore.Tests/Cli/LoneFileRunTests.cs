using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.Runtime.Composer;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli.Repl;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc run Tools.bas</c>, for a file that is no folder's project: the file is a project of its own, named as MS-VBA names a new one, as the language
/// server and the debug adapter name it, so that what the program says of its project is the same wherever it runs.
/// </summary>
[TestClass]
public sealed class LoneFileRunTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-lone-ws");
    private static readonly string ToolsFile = Path.Combine(Root, "Tools.bas");

    private static MockFileSystem Files(string source)
    {
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(Root);
        fileSystem.File.WriteAllText(ToolsFile, source);
        return fileSystem;
    }

    [TestMethod]
    public async Task TheProject_IsNamedAsMSVBANamesANewOne_AndTheProgramAfterTheFile()
    {
        var fileSystem = Files(ModuleWorkspace.StandardModule("Tools", "Public Sub Main()", "End Sub"));

        var workspace = await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), ToolsFile, inItsProject: true);

        Assert.AreEqual(RDCoreProject.DefaultName, workspace.Project.Name);
        Assert.AreEqual("Tools", workspace.ProgramName);
    }

    [TestMethod]
    public async Task AnErrorItRaises_HasTheProjectsName_ForItsSource()
    {
        var fileSystem = Files(ModuleWorkspace.StandardModule("Tools",
            "Public Sub Main()", "    On Error Resume Next", "    Err.Raise 5", "    Debug.Print Err.Source", "End Sub"));
        var output = new StringWriter();
        var error = new StringWriter();
        var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            new DirectoryLibrarySource(new FileSystem(), string.Empty));
        var command = new RunCommand(fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Substitute.For<IErrorDetailsRecorder>(), output, error,
            new ScriptedKeys(interactive: false), Options.Create(new AppOptions()));

        var exit = await command.ExecuteAsync([ToolsFile], CancellationToken.None);

        Assert.AreEqual(ProgramRunner.Completed, exit, error.ToString());
        Assert.AreEqual(RDCoreProject.DefaultName, output.ToString().TrimEnd());
    }
}
