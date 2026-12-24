using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI.App.Commands;
using RDCore.SDK.Client;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;

namespace RDCore.Tests.Cli;

[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class DescribeExtensionCommandTests
{
    private const string Manifest = "extension.manifest.json";

    // built on the platform's own SDK.
    private static ExtensionInfo SampleInfo() => SampleInfo(ExtensionManifestValidationService.SdkVersion);

    // the platform's SDK, moved in the part that compatibility compares (the minor before 1.0, the major from 1.0), and in the patch.
    private static PlatformVersion Sdk(int range = 0, int patch = 0)
    {
        var core = ExtensionManifestValidationService.SdkVersion.Core;
        return PlatformVersion.Parse(core.Major > 0
            ? $"{core.Major + range}.{core.Minor}.{core.Build + patch}"
            : $"0.{core.Minor + range}.{core.Build + patch}");
    }

    private static ExtensionInfo SampleInfo(PlatformVersion? sdk)
        => new()
        {
            Name = "RDCore.Diagnostics.exe",
            Title = "RDCore.Diagnostics",
            Version = new Version(1, 0),
            Publisher = "pub",
            PublisherWebUrl = "",
            Description = "desc",
            FileHash = "hash",
            Capabilities = [new PlatformExtensionServerCapability(nameof(CliCommand))],
            SdkVersion = sdk,
        };

    private static (DescribeExtensionCommand Sut, MockFileSystem Fs, IExtensionsProvider Provider) NewSut(bool unsafeDevMode = false,
        IConsoleMessageWriter? writer = null)
    {
        var options = new SdkAppOptions();
        options.Server.UnsafeDevMode = unsafeDevMode;

        var fs = new MockFileSystem();
        var provider = Substitute.For<IExtensionsProvider>();
        var sut = new DescribeExtensionCommand(writer ?? Substitute.For<IConsoleMessageWriter>(), fs, Options.Create(options), provider);
        return (sut, fs, provider);
    }

    [TestMethod]
    public async Task WithoutDevMode_DoesNotDescribe_ReturnsOne()
    {
        var (sut, _, provider) = NewSut(unsafeDevMode: false);

        var exit = await sut.ExecuteAsync(["RDCore.Diagnostics.exe"], CancellationToken.None);

        Assert.AreEqual(1, exit);
        provider.DidNotReceiveWithAnyArgs().Describe(default!, default!);
    }

    [TestMethod]
    public async Task DevModeSwitch_Alone_Suffices()
    {
        var (sut, fs, provider) = NewSut(unsafeDevMode: false);
        provider.Describe("RDCore.Diagnostics.exe", Arg.Any<string>()).Returns(SampleInfo());

        var exit = await sut.ExecuteAsync(["RDCore.Diagnostics.exe", "--unsafe-dev-mode"], CancellationToken.None);

        Assert.AreEqual(0, exit);
        Assert.IsTrue(fs.File.Exists(Manifest));
        StringAssert.Contains(fs.File.ReadAllText(Manifest), nameof(CliCommand));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("linux-arm64")]
    public async Task TheRuntimeIdentifier_IsTheOneGiven(string? rid)
    {
        var (sut, _, provider) = NewSut(unsafeDevMode: true);
        provider.Describe("RDCore.Diagnostics.exe", Arg.Any<string>(), Arg.Any<string?>()).Returns(SampleInfo());
        string[] args = rid is null ? ["RDCore.Diagnostics.exe"] : ["RDCore.Diagnostics.exe", "--rid", rid];

        Assert.AreEqual(0, await sut.ExecuteAsync(args, CancellationToken.None));

        // none given, the manifest records none.
        provider.Received(1).Describe("RDCore.Diagnostics.exe", Arg.Any<string>(), rid);
    }

    [TestMethod]
    public async Task TheManifest_ReadsBack_WithItsId_FileHash_AndSdkVersion()
    {
        var (sut, fs, provider) = NewSut(unsafeDevMode: true);
        provider.Describe("RDCore.Diagnostics.exe", Arg.Any<string>()).Returns(SampleInfo());

        await sut.ExecuteAsync(["RDCore.Diagnostics.exe"], CancellationToken.None);

        var written = System.Text.Json.JsonSerializer.Deserialize<ExtensionInfo>(fs.File.ReadAllText(Manifest))!;
        Assert.AreEqual("RDCore.Diagnostics", written.Id, "an extension that declares no id is known by its title");
        Assert.AreEqual("hash", written.FileHash);
        Assert.AreEqual(ExtensionManifestValidationService.SdkVersion, written.SdkVersion);
        Assert.IsNull(written.DiagnosticPrefix);
    }

    [TestMethod]
    public async Task NonFilenameArgument_ReturnsOne()
    {
        var (sut, _, provider) = NewSut(unsafeDevMode: true);

        var exit = await sut.ExecuteAsync(["sub/dir/RDCore.Diagnostics.exe"], CancellationToken.None);

        Assert.AreEqual(1, exit);
        provider.DidNotReceiveWithAnyArgs().Describe(default!, default!);
    }

    [TestMethod]
    public async Task ExistingManifest_WithoutOverwrite_IsLeftAlone()
    {
        var (sut, fs, provider) = NewSut(unsafeDevMode: true);
        fs.AddFile(Manifest, new MockFileData("{}"));

        var exit = await sut.ExecuteAsync(["RDCore.Diagnostics.exe"], CancellationToken.None);

        Assert.AreEqual(0, exit);
        Assert.AreEqual("{}", fs.File.ReadAllText(Manifest));
        provider.DidNotReceiveWithAnyArgs().Describe(default!, default!);
    }

    [TestMethod]
    public async Task DescribeReturnsNull_ReturnsOne()
    {
        var (sut, fs, provider) = NewSut(unsafeDevMode: true);
        provider.Describe(Arg.Any<string>(), Arg.Any<string>()).Returns((ExtensionInfo?)null);

        var exit = await sut.ExecuteAsync(["RDCore.Diagnostics.exe"], CancellationToken.None);

        Assert.AreEqual(1, exit);
        Assert.IsFalse(fs.File.Exists(Manifest));
    }

    [TestMethod]
    [DataRow(-1, DisplayName = "an earlier range")]
    [DataRow(1, DisplayName = "a later range")]
    [DataRow(null, DisplayName = "no SDK version")]
    public async Task AnSdkThePlatformCannotLoad_IsRefused_AndNoManifestIsWritten(int? range)
    {
        var sdk = range is { } step ? Sdk(step) : null;
        var writer = Substitute.For<IConsoleMessageWriter>();
        var (sut, fs, provider) = NewSut(unsafeDevMode: true, writer);
        provider.Describe("RDCore.Diagnostics.exe", Arg.Any<string>()).Returns(SampleInfo(sdk));

        Assert.AreEqual(1, await sut.ExecuteAsync(["RDCore.Diagnostics.exe"], CancellationToken.None));
        Assert.IsFalse(fs.File.Exists(Manifest));
        // the message says which SDK the extension is built on, and which this platform needs.
        var built = sdk?.CompatibleRange ?? "?";
        var needed = ExtensionManifestValidationService.SdkVersion.CompatibleRange;
        writer.Received(1).WriteMessage(Arg.Is<ConsoleMessageBuilder>(message => message.Kind == MessageKind.Error
            && message.Body.Contains(built) && message.Body.Contains(needed)));

        fs.AddFile(Manifest, new MockFileData("{}"));

        Assert.AreEqual(1, await sut.ExecuteAsync(["RDCore.Diagnostics.exe", "--overwrite"], CancellationToken.None));
        Assert.AreEqual("{}", fs.File.ReadAllText(Manifest));
    }

    [TestMethod]
    public async Task AnotherPatchOfThePlatformsSdk_IsWritten()
    {
        var (sut, fs, provider) = NewSut(unsafeDevMode: true);
        provider.Describe("RDCore.Diagnostics.exe", Arg.Any<string>()).Returns(SampleInfo(Sdk(patch: 1)));

        Assert.AreEqual(0, await sut.ExecuteAsync(["RDCore.Diagnostics.exe"], CancellationToken.None));
        Assert.IsTrue(fs.File.Exists(Manifest));
    }
}
