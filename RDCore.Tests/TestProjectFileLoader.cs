using System.IO.Abstractions;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;

namespace RDCore.Tests;

/// <summary>The project file loader of a test: over its file system, with no library descriptions and the ANSI code page of the default environment.</summary>
internal static class TestProjectFileLoader
{
    public static ProjectFileLoader Of(IFileSystem fileSystem)
        => new(fileSystem, new CompositeLibrarySource(), RuntimeEnvironmentProfile.Default.AnsiCodePage);
}
