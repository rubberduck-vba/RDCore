using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Runtime.Hosting;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using System.IO.Abstractions;
using static RDCore.Tests.Composer.ComposedProject;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc compose</c>: the composition of a workspace written where a host loads it, and none written of a workspace a module of which does not load.
/// </summary>
[TestClass]
public sealed class ComposeCommandTests
{
    private string _root = string.Empty;

    [TestInitialize]
    public void CreateProjectFolder() => _root = NewFolder();

    [TestCleanup]
    public void DeleteProjectFolder() => Directory.Delete(_root, recursive: true);

    // extensions: the libraries of the platform's extensions, whose descriptions the platform's libraries hold after its own, as rdc's do.
    private static (ComposeCommand Command, List<(MessageKind Kind, string Body)> Messages) Command(ExtensionLibraries? extensions = null)
    {
        var fileSystem = new FileSystem();
        var messages = new List<(MessageKind Kind, string Body)>();
        var writer = Substitute.For<IConsoleMessageWriter>();
        writer.When(each => each.WriteMessage(Arg.Any<ConsoleMessageBuilder>())).Do(call =>
        {
            var message = call.Arg<ConsoleMessageBuilder>();
            messages.Add((message.Kind, string.Concat(message.Parts.OfType<ConsoleMessageBodyPart>().Select(part => part.Body))));
        });
        ILibrarySource libraries = extensions is null
            ? new DirectoryLibrarySource(fileSystem, string.Empty)
            : new CompositeLibrarySource(new DirectoryLibrarySource(fileSystem, string.Empty), extensions);
        var runner = new BenchRunner(
            RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance, libraries);
        return (new ComposeCommand(writer, fileSystem, runner, libraries, NullLoggerFactory.Instance, extensions ?? ProbeLibrary.None()), messages);
    }

    // a project that references the library of an extension: the composition names it, its description is written beside it, and a host that gives the
    // library's code runs the program, which calls it.
    [TestMethod]
    public async Task TheComposition_OfAProjectThatReferencesTheLibraryOfAnExtension_NamesIt_AndAHostThatGivesItRunsIt()
    {
        var extensions = ProbeLibrary.Installed();
        File.WriteAllText(Path.Combine(_root, "Program.bas"), ModuleWorkspace.StandardModule("Program",
            "Public Function Same(ByVal Left As String, ByVal Right As String) As Boolean",
            "Same = Probe.SameText(Left, Right)",
            "End Function"));
        File.WriteAllText(Path.Combine(_root, RDCore.SDK.Workspace.ProjectFile.FileName), $$"""
            { "Version": "1.3", "ProjectInfo": { "Name": "App", "Modules": [ { "RelativeUri": "Program.bas" } ],
              "References": [ { "Name": "{{ProbeLibrary.Name}}" } ] } }
            """);
        var (command, messages) = Command(extensions);

        Assert.AreEqual(0, await command.ExecuteAsync([_root], CancellationToken.None), string.Join("; ", messages));

        var folder = Path.Combine(_root, "bin", "Debug");
        var file = Path.Combine(folder, "App" + ComposedProgramFile.Extension);
        var image = ProgramCompositionImage.Of(await File.ReadAllTextAsync(file), file);
        CollectionAssert.AreEqual(new[] { ProbeLibrary.Name }, image.ExtensionLibraries.ToArray());
        Assert.IsTrue(File.Exists(Path.Combine(folder, RDCore.SDK.Platform.PlatformEnvironment.SymbolsDirectory, ProbeLibrary.Name + ".json")));
        await using var program = await ComposedProgramFile.LoadAsync(file, new ComposedProgramOptions { ExtensionLibraries = extensions.Factories });
        await using var machine = await program.CreateMachineAsync(default);
        AssertReturned("true", await Invoke(machine, "Same", """{"Left":"duck","Right":"duck"}"""));
    }

    // written to bin/<configuration>/ of the workspace, named as its project, the composition loads with no parser, and a machine of it runs the program.
    [TestMethod]
    public async Task TheComposition_IsWrittenInTheWorkspacesBinFolder_AndAHostRunsIt()
    {
        Write(_root);
        var (command, messages) = Command();

        Assert.AreEqual(0, await command.ExecuteAsync([_root, "--configuration", "Release"], CancellationToken.None), string.Join("; ", messages));

        var file = Path.Combine(_root, "bin", "Release", "Composed" + ComposedProgramFile.Extension);
        Assert.IsTrue(File.Exists(file), string.Join("; ", messages));
        await using var program = await ComposedProgramFile.LoadAsync(file);
        await using var machine = await program.CreateMachineAsync(default);
        AssertReturned("42", await Invoke(machine, "Total", """{"A":40,"B":2}"""));
    }

    // a file that is no folder's project is a project of its own, named as MS-VBA names a new one, and its composition is named after the file.
    [TestMethod]
    public async Task TheComposition_OfALoneFile_IsNamedAfterTheFile_ItsProjectAsMSVBANamesANewOne()
    {
        var path = Path.Combine(_root, "Tools.bas");
        File.WriteAllText(path, ModuleWorkspace.StandardModule("Tools", "Public Sub Main()", "End Sub"));
        var (command, messages) = Command();

        Assert.AreEqual(0, await command.ExecuteAsync([path], CancellationToken.None), string.Join("; ", messages));

        var file = Path.Combine(_root, "bin", "Debug", "Tools" + ComposedProgramFile.Extension);
        Assert.IsTrue(File.Exists(file), string.Join("; ", messages));
        Assert.AreEqual(RDCore.SDK.Workspace.RDCoreProject.DefaultName, ProgramCompositionImage.Of(await File.ReadAllTextAsync(file), file).Project.Name);
    }

    // a module that does not parse keeps the workspace from being composed: its problem is said, and nothing is written.
    [TestMethod]
    public async Task AModuleWithASyntaxError_IsSaid_AndNoCompositionIsWritten()
    {
        Write(_root, Program.Replace("End Function", "End Fnuction", StringComparison.Ordinal));
        var (command, messages) = Command();

        Assert.AreEqual(1, await command.ExecuteAsync([_root], CancellationToken.None));

        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "bin")), "nothing is written of a workspace that does not compose");
        Assert.IsTrue(messages.Any(message => message.Kind is MessageKind.Error && message.Body.StartsWith("Program:", StringComparison.Ordinal)),
            string.Join("; ", messages));
    }
}
