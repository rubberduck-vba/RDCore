using Microsoft.Extensions.Logging;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// Contributes <see cref="ICliCommand"/>s to the <see cref="ICliCommandDispatcher"/>. The dispatcher
/// aggregates every registered provider; the native provider is registered first and wins name
/// collisions.
/// </summary>
internal interface ICliCommandProvider
{
    IEnumerable<ICliCommand> GetCommands();
}

/// <summary>
/// The commands built into <c>rdc.exe</c> itself — the CLI advertises this role with its
/// <c>[assembly: ProvidesCorePlatformClientCapability&lt;CliCommand&gt;]</c> declaration.
/// </summary>
internal sealed class NativeCliCommandProvider(IEnumerable<ICliCommand> commands) : ICliCommandProvider
{
    public IEnumerable<ICliCommand> GetCommands() => commands;
}

// the verbs of the discovered extensions that declare the CliCommand capability, as their manifests describe them: each runs through the language server,
// in a platform brought up for it.
internal sealed class ExtensionCliCommandProvider(IExtensionsProvider extensions, System.IO.Abstractions.IFileSystem fileSystem,
    ILogger<ExtensionCliCommandProvider> logger) : ICliCommandProvider
{
    public IEnumerable<ICliCommand> GetCommands()
    {
        foreach (var extension in extensions.Discover())
        {
            if (!extension.Capabilities.Any(capability => capability.Name == nameof(CliCommand) && capability.IsSupported))
            {
                continue;
            }

            logger.LogDebug("extension {Title} advertises {Capability}: {Verbs}", extension.Title, nameof(CliCommand),
                string.Join(", ", extension.Verbs.Select(verb => verb.Name)));
            foreach (var verb in extension.Verbs)
            {
                yield return new ExtensionVerbCommand(verb, fileSystem, System.Console.Out, System.Console.Error);
            }
        }
    }
}
