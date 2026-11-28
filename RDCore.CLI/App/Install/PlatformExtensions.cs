using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;

namespace RDCore.CLI.App.Install;

/// <summary>
/// The extensions of a platform tree, as <c>rdc install</c>, <c>rdc uninstall</c> and <c>rdc extensions</c> work on them.
/// </summary>
internal static class PlatformExtensions
{
    /// <summary>
    /// The platform at <paramref name="tree"/> as an extension package is installed into it: its <c>Extensions</c> folder, where the language
    /// server finds its extensions, the RDCore.SDK this <c>rdc</c> runs with, the system its <c>rdcore.json</c> names, and the extension it
    /// bundles.
    /// </summary>
    /// <param name="tree">The platform root: the folder of its <c>rdcore.json</c>.</param>
    /// <param name="extensionsPath">The platform's extensions folder, relative to its root (<c>Platform.Extensions.Path</c>).</param>
    /// <remarks>
    /// <c>rdc install</c> deploys the tree <c>rdc</c> runs from, so the RDCore.SDK of every tree it works on is the one it runs with.
    /// </remarks>
    public static ExtensionTarget Of(string tree, string extensionsPath)
    {
        var manifest = RDCoreLanguageServerLaunch.ReadManifest(tree);
        return new ExtensionTarget(Path.Combine(tree, extensionsPath), ExtensionManifestValidationService.SdkVersion, manifest.RuntimeIdentifier,
            manifest.CoreExtension);
    }
}
