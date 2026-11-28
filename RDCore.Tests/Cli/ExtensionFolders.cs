using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using System.Text.Json;

namespace RDCore.Tests.Cli;

/// <summary>
/// Extensions as <c>rdc describe-ext</c> leaves them, and their packages, for the <c>rdc</c> verbs that install, list and remove them.
/// </summary>
internal static class ExtensionFolders
{
    public const string Title = "RDCore.Web";

    /// <summary>
    /// The runtime identifier of the platform trees the tests make.
    /// </summary>
    public static string Rid => OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";

    public static string Executable => "RDCore.Web.Host" + (OperatingSystem.IsWindows() ? ".exe" : string.Empty);

    /// <summary>
    /// A platform tree in <paramref name="folder"/>, as <c>rdc</c> runs from one: <c>rdcore.json</c>, naming the tests' system, and the
    /// language server it names.
    /// </summary>
    /// <param name="folder">The test's folder.</param>
    /// <returns>The tree.</returns>
    public static string Tree(string folder)
    {
        var tree = Path.Combine(folder, "tree");
        Directory.CreateDirectory(Path.Combine(tree, "RDCore.LanguageServer"));
        var exe = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        File.WriteAllText(Path.Combine(tree, "RDCore.LanguageServer", "RDCore.LanguageServer" + exe), "server");
        File.WriteAllText(Path.Combine(tree, "rdcore.json"), $$"""
            {
              "platformVersion": "0.2.0",
              "rid": "{{Rid}}",
              "langService": "RDCore.LanguageServer/RDCore.LanguageServer{{exe}}"
            }
            """);
        return tree;
    }

    /// <summary>
    /// A described extension in <paramref name="extensionsFolder"/>: its executable, a library, and a manifest that lists both; built on
    /// the RDCore.SDK this <c>rdc</c> runs with, for the tests' platforms, unless the test says otherwise.
    /// </summary>
    /// <param name="extensionsFolder">The folder the extension's own folder is made in.</param>
    /// <param name="version">The extension's version.</param>
    /// <param name="sdk">The RDCore.SDK it was built on.</param>
    /// <param name="rid">The runtime identifier it was published for.</param>
    /// <param name="title">Its title, and the name of its folder.</param>
    /// <returns>The extension's folder.</returns>
    public static string Described(string extensionsFolder, string version, PlatformVersion? sdk = null, string? rid = null, string title = Title)
    {
        var folder = Path.Combine(extensionsFolder, title);
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllText(Path.Combine(folder, Executable), "host " + version);
        File.WriteAllText(Path.Combine(folder, "lib", "RDCore.Web.dll"), "library " + version);
        var hashes = ExtensionFileHashes.Of(folder);
        var manifest = new ExtensionPackageManifest
        {
            Title = title,
            Name = Executable,
            Version = System.Version.Parse(version),
            FileHash = hashes[Executable],
            FileHashes = hashes,
            SdkVersion = sdk ?? ExtensionManifestValidationService.SdkVersion,
            RuntimeIdentifier = rid ?? Rid,
        };
        File.WriteAllText(Path.Combine(folder, ExtensionPackageManifest.FileName), JsonSerializer.Serialize(manifest));
        return folder;
    }

    /// <summary>
    /// The package of a described extension, made in a folder of its own under <paramref name="folder"/>.
    /// </summary>
    /// <param name="folder">The test's folder.</param>
    /// <param name="version">The extension's version.</param>
    /// <param name="sdk">The RDCore.SDK it was built on.</param>
    /// <param name="rid">The runtime identifier it was published for.</param>
    /// <param name="title">Its title.</param>
    /// <returns>The package's path.</returns>
    public static string Package(string folder, string version, PlatformVersion? sdk = null, string? rid = null, string title = Title)
    {
        var packages = Path.Combine(folder, "packages", Guid.NewGuid().ToString("N"));
        var extension = Described(packages, version, sdk, rid, title);
        var zip = Path.Combine(packages, title + ".zip");
        Assert.AreEqual(ExtensionPackOutcome.Packed, ExtensionPackage.Pack(extension, zip));
        return zip;
    }

    /// <summary>
    /// An RDCore.SDK version this <c>rdc</c> cannot run an extension of: the next minor version before 1.0, the next major after.
    /// </summary>
    public static PlatformVersion IncompatibleSdk
    {
        get
        {
            var core = ExtensionManifestValidationService.SdkVersion.Core;
            var next = PlatformVersion.Parse(core.Major > 0 ? $"{core.Major + 1}.0.0" : $"0.{core.Minor + 1}.0");
            Assert.IsFalse(ExtensionManifestValidationService.SdkVersion.IsCompatibleWith(next));
            return next;
        }
    }

    /// <summary>
    /// The content of the installed extension's executable: <c>host</c> and its version.
    /// </summary>
    /// <param name="extensionsFolder">The platform's extensions folder.</param>
    /// <param name="title">The extension's title.</param>
    /// <returns>The content; null when the extension is not installed.</returns>
    public static string? Installed(string extensionsFolder, string title = Title)
    {
        var executable = Path.Combine(extensionsFolder, title, Executable);
        return File.Exists(executable) ? File.ReadAllText(executable) : null;
    }
}
