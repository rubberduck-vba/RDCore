using RDCore.CLI.App.Commands;
using RDCore.SDK.Extensibility.Commands;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli;

// an extension's verb refuses a command line that names no workspace it can load before it brings the platform up: exit code 2, the reason on standard error,
// nothing on standard output.
[TestClass]
public sealed class ExtensionVerbCommandTests
{
    private static readonly ExtensionVerb Test = new()
    {
        Name = "test",
        Summaries = new() { ["en"] = "Runs the tests." },
        Workspace = CliVerbWorkspace.FirstArgument,
    };

    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    [TestMethod]
    [DataRow("", DisplayName = "no argument")]
    [DataRow("--report junit out.xml", DisplayName = "an option first")]
    public async Task AVerbOfTheFirstArgument_WithoutAWorkspace_IsRefused(string commandLine)
    {
        var sut = new ExtensionVerbCommand(Test, new MockFileSystem(), _output, _error);

        var exitCode = await sut.ExecuteAsync(commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries), CancellationToken.None);

        Assert.AreEqual(ExtensionVerbCommand.Refused, exitCode);
        Assert.AreEqual(string.Format(CLI.Resources.ExtensionVerb_Usage, "test") + Environment.NewLine, _error.ToString());
        Assert.AreEqual(string.Empty, _output.ToString());
    }

    [TestMethod]
    public async Task AVerbOfTheFirstArgument_WithAMissingFolder_IsRefused()
    {
        var fileSystem = new MockFileSystem();
        var missing = fileSystem.Path.GetFullPath("NoSuchWorkspace");
        var sut = new ExtensionVerbCommand(Test, fileSystem, _output, _error);

        var exitCode = await sut.ExecuteAsync(["NoSuchWorkspace", "--report", "junit", "out.xml"], CancellationToken.None);

        Assert.AreEqual(ExtensionVerbCommand.Refused, exitCode);
        Assert.AreEqual(string.Format(CLI.Resources.ExtensionVerb_NoSuchWorkspace, missing) + Environment.NewLine, _error.ToString());
        Assert.AreEqual(string.Empty, _output.ToString());
    }
}
