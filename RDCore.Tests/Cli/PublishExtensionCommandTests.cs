using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI.App.Commands;
using RDCore.CLI.App.Install;
using RDCore.CLI.ConsoleIO;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc publish-ext</c> publishes an extension's host project, describes it and packs it into the package <c>rdc install</c> takes.
/// <c>dotnet publish</c> and the SDK's describe are the publisher's: here, a publisher that writes the files <c>dotnet publish</c> writes
/// for an application, and describes them as the SDK does.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class PublishExtensionCommandTests
{
    private string _folder = null!;
    private string _project = null!;
    private string _output = null!;
    private string _tree = null!;
    private SdkAppOptions _options = null!;

    [TestInitialize]
    public void Initialize()
    {
        _folder = Path.Combine(Path.GetTempPath(), "RDCore", "publish-ext", Guid.NewGuid().ToString("N"));
        _project = Path.Combine(_folder, "src", "RDCore.Web.Host.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(_project)!);
        File.WriteAllText(_project, "<Project />");
        _output = Path.Combine(_folder, "out");
        _tree = ExtensionFolders.Tree(_folder);
        _options = new SdkAppOptions();
        _options.Platform.Extensions.Allowed.Add(ExtensionFolders.Title);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // a folder of the temporary folder; left for the system to clean.
        }
    }

    private Task<int> PublishAsync(FakePublisher publisher, params string[] args)
        => new PublishExtensionCommand(Substitute.For<IConsoleMessageWriter>(), Options.Create(_options), publisher,
            new InstallLocations(_tree, Path.Combine(_folder, "Platform"), Path.Combine(_folder, "home"), string.Empty, null), Staging)
            .ExecuteAsync(args, CancellationToken.None);

    private string Staging => Path.Combine(_folder, "staging");

    private string[] Arguments(params string[] more)
        => [_project, "--title", ExtensionFolders.Title, "--rid", ExtensionFolders.Rid, "--output", _output, .. more];

    private string PackageOf(string version) => Path.Combine(_output, $"{ExtensionFolders.Title}-{System.Version.Parse(version)}-{ExtensionFolders.Rid}.zip");

    [TestMethod]
    public async Task AnExtension_IsPackedIntoThePackageInstallTakes_NamedByItsTitleVersionAndSystem()
    {
        var publisher = new FakePublisher("1.2.0.0");

        Assert.AreEqual(0, await PublishAsync(publisher, Arguments()));

        var manifest = ExtensionPackage.ReadManifest(PackageOf("1.2.0.0"));
        Assert.IsNotNull(manifest);
        Assert.AreEqual(ExtensionFolders.Title, manifest.Title);
        Assert.AreEqual(ExtensionFolders.Rid, manifest.RuntimeIdentifier);
        Assert.AreEqual(ExtensionFolders.Executable, manifest.Name);
        // what the package holds is what dotnet publish wrote, and only that: rdc install refuses a package whose files differ from its list.
        CollectionAssert.AreEquivalent(publisher.Written.Keys.ToArray(), manifest.FileHashes!.Keys.ToArray());
        Assert.IsFalse(Directory.Exists(publisher.Folder), "the published folder is not kept");
        Assert.IsEmpty(Directory.GetFileSystemEntries(Staging), "nor its lock");
        Assert.IsNull(ExtensionFolders.Installed(Path.Combine(_tree, "Extensions")), "nothing is installed without --install");
    }

    [TestMethod]
    public async Task AFolderARunLeft_IsDeletedByTheNextRun_AndOneARunHolds_IsNot()
    {
        // what a run leaves on Windows: describe loaded the extension's assembly, which stays until rdc ends.
        foreach (var name in (string[])["left", "held"])
        {
            Directory.CreateDirectory(Path.Combine(Staging, name, ExtensionFolders.Title));
            File.WriteAllText(Path.Combine(Staging, name, ExtensionFolders.Title, "RDCore.Web.Host.dll"), "assembly");
            File.WriteAllText(Path.Combine(Staging, name + ".lock"), string.Empty);
        }

        using (new FileStream(Path.Combine(Staging, "held.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.AreEqual(0, await PublishAsync(new FakePublisher("1.0.0.0"), Arguments()));
        }

        CollectionAssert.AreEquivalent(new[] { "held", "held.lock" }, Directory.GetFileSystemEntries(Staging).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public async Task ThePublish_IsOfTheProject_ForTheSystemGiven_IntoAFolderNamedByTheTitle_WithWhatFollowsTheMarker()
    {
        var publisher = new FakePublisher("1.0.0.0");

        Assert.AreEqual(0, await PublishAsync(publisher, [_project, "--title", ExtensionFolders.Title, "--output", _output, "--", "-p:Feed=x"]));

        Assert.AreEqual(_project, publisher.Project);
        Assert.AreEqual("Release", publisher.Configuration);
        Assert.AreEqual(PlatformManifest.MachineRuntimeIdentifier, publisher.RuntimeIdentifier, "this machine's, when none is given");
        Assert.AreEqual(ExtensionFolders.Title, Path.GetFileName(publisher.Folder));
        CollectionAssert.AreEqual(new[] { "-p:Feed=x" }, publisher.PassThrough!.ToArray());
    }

    [TestMethod]
    public async Task WithInstall_ThePackage_IsInstalledIntoThePlatformRdcRunsFrom()
    {
        Assert.AreEqual(0, await PublishAsync(new FakePublisher("1.0.0.0"), Arguments("--install")));

        Assert.AreEqual(FakePublisher.HostContent, ExtensionFolders.Installed(Path.Combine(_tree, "Extensions")));
    }

    [TestMethod]
    public async Task WithInstallAndForce_AnOlderVersion_ReplacesTheInstalledOne()
    {
        var extensions = Path.Combine(_tree, "Extensions");
        ExtensionFolders.Described(extensions, "2.0.0");

        Assert.AreEqual(1, await PublishAsync(new FakePublisher("1.0.0.0"), Arguments("--install")));
        Assert.AreEqual("host 2.0.0", ExtensionFolders.Installed(extensions));

        Assert.AreEqual(0, await PublishAsync(new FakePublisher("1.0.0.0"), Arguments("--install", "--force")));
        Assert.AreEqual(FakePublisher.HostContent, ExtensionFolders.Installed(extensions));
    }

    [TestMethod]
    [DataRow(1, "a publish that fails")]
    [DataRow(0, "a publish of no application")]
    public async Task WhatIsNotAPublishedApplication_IsNotPacked(int exitCode, string what)
    {
        var publisher = new FakePublisher("1.0.0.0") { ExitCode = exitCode, WritesAnApplication = false };

        Assert.AreEqual(1, await PublishAsync(publisher, Arguments()), what);

        Assert.IsFalse(Directory.Exists(_output) && Directory.EnumerateFiles(_output).Any(), what);
        Assert.IsFalse(Directory.Exists(publisher.Folder), "the published folder is not kept");
    }

    [TestMethod]
    [DataRow("--force", "--force without --install")]
    [DataRow("--title=a/b", "a title that is no folder name")]
    [DataRow("--title=..", "a title that is no folder name")]
    public async Task ArgumentsThatCannotBePublished_PublishNothing(string argument, string what)
    {
        var publisher = new FakePublisher("1.0.0.0");
        string[] args = argument.StartsWith("--title=", StringComparison.Ordinal)
            ? [_project, "--title", argument["--title=".Length..], "--output", _output]
            : Arguments(argument);

        Assert.AreEqual(2, await PublishAsync(publisher, args), what);

        Assert.IsNull(publisher.Project, what);
    }

    [TestMethod]
    public async Task AMissingProject_IsNotPublished()
    {
        var publisher = new FakePublisher("1.0.0.0");
        File.Delete(_project);

        Assert.AreEqual(1, await PublishAsync(publisher, Arguments()));

        Assert.IsNull(publisher.Project);
    }

    // writes what dotnet publish writes for an application: its assembly, runtimeconfig.json and apphost, and a dependency; describes them as the
    // SDK does, from the files.
    private sealed class FakePublisher(string version) : IExtensionPublisher
    {
        public const string HostContent = "published host";

        public int ExitCode { get; init; }

        public bool WritesAnApplication { get; init; } = true;

        public string? Project { get; private set; }
        public string? Configuration { get; private set; }
        public string? RuntimeIdentifier { get; private set; }
        public string? Folder { get; private set; }
        public IReadOnlyList<string>? PassThrough { get; private set; }
        public IReadOnlyDictionary<string, string> Written { get; private set; } = new Dictionary<string, string>();

        public Task<int> PublishAsync(string project, string configuration, string runtimeIdentifier, string output,
            IReadOnlyList<string> passThrough, CancellationToken token)
        {
            (Project, Configuration, RuntimeIdentifier, Folder, PassThrough) = (project, configuration, runtimeIdentifier, output, passThrough);
            Directory.CreateDirectory(Path.Combine(output, "lib"));
            File.WriteAllText(Path.Combine(output, "lib", "RDCore.Web.dll"), "library");
            if (WritesAnApplication)
            {
                File.WriteAllText(Path.Combine(output, "RDCore.Web.Host.dll"), "assembly");
                File.WriteAllText(Path.Combine(output, "RDCore.Web.Host.runtimeconfig.json"), "{}");
                File.WriteAllText(Path.Combine(output, ExtensionFolders.Executable), HostContent);
            }

            Written = ExtensionFileHashes.Of(output);
            return Task.FromResult(ExitCode);
        }

        public ExtensionInfo? Describe(string extensionsFolder, string executable, string description, string runtimeIdentifier)
        {
            var folder = Path.GetDirectoryName(executable)!;
            Assert.AreEqual(Path.GetFullPath(extensionsFolder), Path.GetFullPath(Path.GetDirectoryName(folder)!),
                "the SDK describes an extension in a folder of the extensions folder");
            var hashes = ExtensionFileHashes.Of(folder);
            return new ExtensionInfo
            {
                Name = Path.GetFileName(executable),
                Title = Path.GetFileName(folder),
                Version = System.Version.Parse(version),
                Publisher = "pub",
                PublisherWebUrl = string.Empty,
                Description = description,
                FileHash = hashes[Path.GetFileName(executable)],
                FileHashes = hashes,
                Capabilities = [],
                SdkVersion = ExtensionManifestValidationService.SdkVersion,
                RuntimeIdentifier = runtimeIdentifier,
            };
        }
    }
}
