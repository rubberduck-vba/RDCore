using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI.App.Commands;
using RDCore.CLI.App.Install;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Server.Configuration;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc install &lt;package&gt;</c>, <c>rdc uninstall</c> and <c>rdc extensions</c> work on the extensions of the platform <c>rdc</c> runs
/// from. Every row works in a folder of its own.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class ExtensionVerbsTests
{
    private const string Bundled = "RDCore.Diagnostics";

    private string _folder = null!;
    private string _tree = null!;
    private SdkAppOptions _options = null!;
    private List<(MessageKind Kind, string Body)> _messages = null!;

    [TestInitialize]
    public void Initialize()
    {
        _folder = Path.Combine(Path.GetTempPath(), "RDCore", "extension-verbs", Guid.NewGuid().ToString("N"));
        _tree = Path.Combine(_folder, "tree");
        Directory.CreateDirectory(Path.Combine(_tree, "RDCore.LanguageServer"));
        var exe = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        File.WriteAllText(Path.Combine(_tree, "RDCore.LanguageServer", "RDCore.LanguageServer" + exe), "server");
        File.WriteAllText(Path.Combine(_tree, "rdcore.json"), $$"""
            {
              "platformVersion": "0.2.0",
              "rid": "{{ExtensionFolders.Rid}}",
              "langService": "RDCore.LanguageServer/RDCore.LanguageServer{{exe}}"
            }
            """);
        _options = new SdkAppOptions();
        _options.Platform.Extensions.Allowed.Add(ExtensionFolders.Title);
        _messages = [];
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

    private string Extensions => Path.Combine(_tree, "Extensions");

    private string Root => Path.Combine(_folder, "Platform");

    private InstallLocations Locations => new(_tree, Root, Path.Combine(_folder, "home"), string.Empty, null);

    private IConsoleMessageWriter Writer()
    {
        var writer = Substitute.For<IConsoleMessageWriter>();
        writer.When(w => w.WriteMessage(Arg.Any<ConsoleMessageBuilder>()))
            .Do(call => _messages.Add((call.Arg<ConsoleMessageBuilder>().Kind,
                string.Concat(call.Arg<ConsoleMessageBuilder>().Parts.OfType<ConsoleMessageBodyPart>().Select(part => part.Body)))));
        return writer;
    }

    private string[] Errors => [.. _messages.Where(message => message.Kind == MessageKind.Error).Select(message => message.Body)];

    private Task<int> InstallAsync(params string[] args)
        => new InstallCommand(Writer(), Options.Create(_options), Locations).ExecuteAsync(args, CancellationToken.None);

    private Task<int> UninstallAsync(params string[] args)
        => new UninstallCommand(Writer(), Options.Create(_options), Locations).ExecuteAsync(args, CancellationToken.None);

    private Task<int> ListAsync(IExtensionsProvider provider, params string[] args)
        => new ExtensionsCommand(Writer(), Options.Create(_options), provider, Locations).ExecuteAsync(args, CancellationToken.None);

    [TestMethod]
    public async Task APackage_IsInstalledIntoThePlatformRdcRunsFrom()
    {
        Assert.AreEqual(0, await InstallAsync(ExtensionFolders.Package(_folder, "1.0.0")));

        Assert.AreEqual("host 1.0.0", ExtensionFolders.Installed(Extensions));
        Assert.IsTrue(File.Exists(Path.Combine(Extensions, ExtensionFolders.Title, "lib", "RDCore.Web.dll")));
        Assert.IsFalse(Directory.Exists(Path.Combine(Root, "versions")), "an extension does not deploy the platform");
    }

    [TestMethod]
    public async Task AnExtensionThePlatformDoesNotAllow_IsNotInstalled()
    {
        _options.Platform.Extensions.Allowed.Remove(ExtensionFolders.Title);

        Assert.AreEqual(1, await InstallAsync(ExtensionFolders.Package(_folder, "1.0.0")));

        Assert.IsNull(ExtensionFolders.Installed(Extensions));
        Assert.HasCount(1, Errors);
        StringAssert.Contains(Errors[0], ExtensionFolders.Title);
    }

    [TestMethod]
    [DataRow("sdk")]
    [DataRow("rid")]
    public async Task APackageThePlatformCannotRun_IsNotInstalled_AndTheErrorSaysWhy(string why)
    {
        var package = why == "sdk"
            ? ExtensionFolders.Package(_folder, "1.0.0", ExtensionFolders.IncompatibleSdk)
            : ExtensionFolders.Package(_folder, "1.0.0", rid: "osx-arm64");

        Assert.AreEqual(1, await InstallAsync(package));

        Assert.IsNull(ExtensionFolders.Installed(Extensions));
        Assert.HasCount(1, Errors);
        // both sides: what the package needs, and what the platform is.
        string[] tokens = why == "sdk"
            ? [ExtensionFolders.IncompatibleSdk.CompatibleRange, ExtensionManifestValidationService.SdkVersion.CompatibleRange]
            : ["osx-arm64", ExtensionFolders.Rid];
        foreach (var token in tokens)
        {
            StringAssert.Contains(Errors[0], token);
        }
    }

    [TestMethod]
    public async Task ANewerVersion_ReplacesTheInstalledOne_AnOlderOneOnlyWithForce()
    {
        Assert.AreEqual(0, await InstallAsync(ExtensionFolders.Package(_folder, "1.0.0")));
        Assert.AreEqual(0, await InstallAsync(ExtensionFolders.Package(_folder, "2.0.0")));
        Assert.AreEqual("host 2.0.0", ExtensionFolders.Installed(Extensions));

        Assert.AreEqual(1, await InstallAsync(ExtensionFolders.Package(_folder, "1.0.0")));
        Assert.AreEqual("host 2.0.0", ExtensionFolders.Installed(Extensions));

        Assert.AreEqual(0, await InstallAsync(ExtensionFolders.Package(_folder, "1.0.0"), "--force"));
        Assert.AreEqual("host 1.0.0", ExtensionFolders.Installed(Extensions));
    }

    [TestMethod]
    [DataRow("--path-only")]
    [DataRow("--no-modify-path")]
    public async Task APackage_IsRefused_WithThePlatformsOwnOptions(string option)
    {
        Assert.AreEqual(2, await InstallAsync(ExtensionFolders.Package(_folder, "1.0.0"), option));

        Assert.IsNull(ExtensionFolders.Installed(Extensions));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("not a zip")]
    public async Task WhatIsNoPackage_IsRefused(string what)
    {
        var package = Path.Combine(_folder, "RDCore.Web.zip");
        if (what == "not a zip")
        {
            File.WriteAllText(package, "text");
        }

        Assert.AreEqual(1, await InstallAsync(package));

        Assert.IsNull(ExtensionFolders.Installed(Extensions));
        Assert.HasCount(1, Errors);
        StringAssert.Contains(Errors[0], package);
    }

    [TestMethod]
    public async Task InAFolderThatIsNoPlatform_NothingIsInstalled()
    {
        File.Delete(Path.Combine(_tree, "rdcore.json"));

        Assert.AreEqual(1, await InstallAsync(ExtensionFolders.Package(_folder, "1.0.0")));

        Assert.IsNull(ExtensionFolders.Installed(Extensions));
    }

    [TestMethod]
    public async Task AnInstalledExtension_IsUninstalled()
    {
        ExtensionFolders.Described(Extensions, "1.0.0");

        Assert.AreEqual(0, await UninstallAsync(ExtensionFolders.Title));

        Assert.IsFalse(Directory.Exists(Path.Combine(Extensions, ExtensionFolders.Title)));
    }

    [TestMethod]
    public async Task TheBundledExtension_IsNotUninstalled()
    {
        ExtensionFolders.Described(Extensions, "1.0.0", title: Bundled);

        Assert.AreEqual(1, await UninstallAsync(Bundled));

        Assert.AreEqual("host 1.0.0", ExtensionFolders.Installed(Extensions, Bundled));
    }

    [TestMethod]
    public async Task AnExtensionThatIsNotInstalled_IsNotUninstalled()
    {
        Assert.AreEqual(1, await UninstallAsync(ExtensionFolders.Title));

        Assert.HasCount(1, Errors);
        StringAssert.Contains(Errors[0], ExtensionFolders.Title);
    }

    [TestMethod]
    public async Task EachExtension_IsListed_WithItsVersion_AndWhetherThePlatformLoadsIt()
    {
        ExtensionFolders.Described(Extensions, "1.0.0", title: Bundled);
        ExtensionFolders.Described(Extensions, "2.1.0");
        var provider = Substitute.For<IExtensionsProvider>();
        provider.Discover().Returns([Loaded(Bundled)]);

        Assert.AreEqual(0, await ListAsync(provider));

        Assert.HasCount(2, _messages);
        var bundled = _messages.Single(message => message.Body.Contains(Bundled));
        Assert.AreEqual(MessageKind.Information, bundled.Kind, "loaded");
        StringAssert.Contains(bundled.Body, RDCore.CLI.Resources.Extensions_Bundled);
        StringAssert.Contains(bundled.Body, "1.0.0");
        var installed = _messages.Single(message => message.Body.Contains(ExtensionFolders.Title));
        Assert.AreEqual(MessageKind.Warning, installed.Kind, "not loaded");
        StringAssert.Contains(installed.Body, RDCore.CLI.Resources.Extensions_Installed);
        StringAssert.Contains(installed.Body, "2.1.0");
        StringAssert.Contains(installed.Body, ExtensionManifestValidationService.SdkVersion.Text);
    }

    [TestMethod]
    public async Task NoExtensions_AreListedAsNone()
    {
        Assert.AreEqual(0, await ListAsync(Substitute.For<IExtensionsProvider>()));

        Assert.HasCount(1, _messages);
        Assert.AreEqual(MessageKind.Information, _messages[0].Kind);
        StringAssert.Contains(_messages[0].Body, Extensions);
    }

    [TestMethod]
    public async Task TheList_TakesNoArguments()
        => Assert.AreEqual(2, await ListAsync(Substitute.For<IExtensionsProvider>(), "RDCore.Web"));

    private static ExtensionInfo Loaded(string title)
        => new()
        {
            Name = title + ".exe",
            Title = title,
            Version = new Version(1, 0),
            Publisher = "pub",
            PublisherWebUrl = string.Empty,
            Description = "desc",
            FileHash = "hash",
            Capabilities = [],
        };
}
