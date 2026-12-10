using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.LanguageServer.Debugging;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The workspace a debug adapter is started with: a relative one is read against the current directory, the folder the adapter was started in, and an adapter
/// started on none is started on a scratch workspace.
/// </summary>
[TestClass]
public sealed class DebugAdapterArgumentsTests
{
    // the root the components of the platform are told: a URI's path, with the drive of a Windows path in lower case.
    private static string Root(string path) => ((DocumentUri)Path.GetFullPath(path)).GetFileSystemPath();

    // an adapter started on a folder is started on it.
    private static string Given(string? workspace)
        => workspace is { Length: > 0 } ? workspace : throw new AssertFailedException("the adapter was given no workspace");

    [TestMethod]
    [DataRow(".", DisplayName = "the current folder")]
    [DataRow("Ledger", DisplayName = "a folder in the current one")]
    public void ARelativeWorkspace_IsTheFolderItNamesInTheCurrentDirectory(string workspace)
        // read as a URI, "." would be the root of the drive, and "Ledger" a folder there.
        => Assert.AreEqual(Root(workspace), DebugAdapterHost.Arguments(["--workspace", workspace], Given).WorkspaceUri);

    [TestMethod]
    public void AWorkspaceURI_IsTheFolderItNames()
    {
        var folder = Path.Combine(Path.GetTempPath(), "Ledger");

        Assert.AreEqual(Root(folder), DebugAdapterHost.Arguments(["--workspace", new Uri(folder).AbsoluteUri], Given).WorkspaceUri);
    }

    // F5 on a file with no folder open starts the adapter on no workspace: it is started on the scratch one, said as every other root is.
    [TestMethod]
    public void NoWorkspace_IsTheScratchWorkspace()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "RDCore", "scratch", "4242");

        Assert.AreEqual(Root(scratch), DebugAdapterHost.Arguments([], given => given is { Length: > 0 } ? given : scratch).WorkspaceUri);
    }
}
