using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.App.Commands;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Commands;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.Cli;

[TestClass]
public sealed class CliCommandProviderTests
{
    private sealed class FakeCommand : ICliCommand
    {
        public string Name => "fake";
        public IReadOnlyList<string> Aliases => [];
        public string Summary => "fake";
        public Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token) => Task.FromResult(0);
    }

    private static ExtensionInfo Extension(params PlatformExtensionServerCapability[] capabilities)
        => new()
        {
            Name = "Ext.exe",
            Title = "Ext",
            Version = new Version(1, 0),
            Publisher = "pub",
            PublisherWebUrl = "",
            Description = "desc",
            FileHash = "hash",
            Capabilities = capabilities,
        };

    [TestMethod]
    public void Native_ReturnsInjectedCommands()
    {
        ICliCommand[] commands = [new FakeCommand()];
        var sut = new NativeCliCommandProvider(commands);

        CollectionAssert.AreEquivalent(commands, sut.GetCommands().ToArray());
    }

    // the manifest's verbs become commands only for an extension that declares the CliCommand capability.
    [TestMethod]
    public void Extension_VerbsOfAnExtensionDeclaringCliCommand_AreCommands()
    {
        var extensions = Substitute.For<IExtensionsProvider>();
        extensions.Discover().Returns(
        [
            Extension(new PlatformExtensionServerCapability(nameof(CliCommand))) with { Verbs = [Verb("test", "t")] },
            Extension(new PlatformExtensionServerCapability("SomethingElse")) with { Verbs = [Verb("other")] },
            Extension(new PlatformExtensionServerCapability(nameof(CliCommand), IsSupported: false)) with { Verbs = [Verb("unsupported")] },
        ]);
        var sut = new ExtensionCliCommandProvider(extensions, new MockFileSystem(), NullLogger<ExtensionCliCommandProvider>.Instance);

        var command = Assert.ContainsSingle(sut.GetCommands());
        Assert.IsInstanceOfType<ExtensionVerbCommand>(command);
        Assert.AreEqual("test", command.Name);
        CollectionAssert.AreEqual(new[] { "t" }, command.Aliases.ToArray());
        Assert.AreEqual("Runs test.", command.Summary);
    }

    private static ExtensionVerb Verb(string name, params string[] aliases)
        => new() { Name = name, Aliases = aliases, Summaries = new() { ["en"] = $"Runs {name}." } };
}
