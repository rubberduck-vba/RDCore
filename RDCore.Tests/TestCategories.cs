namespace RDCore.Tests;

/// <summary>
/// The categories a test class is filtered by (<c>dotnet test --filter TestCategory=...</c>).
/// </summary>
internal static class TestCategories
{
    /// <summary>
    /// The tests that run on macOS, where the whole suite takes too long: the file system (the file statements and functions, workspaces loaded,
    /// saved, imported and watched, <c>rdc build</c> and <c>rdc install</c>), the processes and pipes the platform starts and talks through, a program
    /// parsed, bound and run, and a few diagnostics. A few tests of each, across the platform; Windows and Linux run the whole suite. At most
    /// 1000 tests (<c>tools/ci/Invoke-WideTests.ps1</c> counts them, and fails above that).
    /// </summary>
    public const string Wide = "Wide";

    /// <summary>
    /// The tests that take longer than about 200 ms, which continuous integration leaves out (<c>--filter TestCategory!=Slow</c>): every test that
    /// starts a process (the platform's, an external host, a built program), and the few tests whose subject takes long to cover (a sweep of the
    /// benchmark corpus). They run on demand, in the Slow Tests workflow (<c>.github/workflows/slow-tests.yml</c>), or with
    /// <c>dotnet test RDCore.slnx --filter TestCategory=Slow</c>.
    /// </summary>
    public const string Slow = "Slow";
}
