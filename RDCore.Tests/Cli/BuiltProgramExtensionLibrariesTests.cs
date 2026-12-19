using RDCore.Runtime.Support.Build;
using RDCore.SDK.Extensibility.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// A built program owns the libraries of the extensions in its folder: they are made for its run and disposed of once the run is over, however it ends,
/// so that what a factory holds (a pool of connections) is given back. Libraries its caller gives are the caller's.
/// </summary>
[TestClass]
public sealed class BuiltProgramExtensionLibrariesTests
{
    [TestMethod]
    public async Task TheLibrariesMadeForTheRun_AreDisposedOf_WhenItIsOver()
    {
        var made = ProbeLibrary.None();
        IReadOnlyList<LoadedExtensionLibrary>? seen = null;

        var exit = await BuiltProgram.WithExtensionLibrariesAsync(null, () => made, loaded =>
        {
            seen = loaded;
            _ = made.Factories;
            return Task.FromResult(7);
        });

        Assert.AreEqual(7, exit);
        Assert.IsNotNull(seen, "the run ran with the libraries made for it");
        Assert.ThrowsExactly<ObjectDisposedException>(() => made.Factories);
    }

    [TestMethod]
    public async Task TheLibrariesMadeForTheRun_AreDisposedOf_WhenItThrows()
    {
        var made = ProbeLibrary.None();

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => BuiltProgram.WithExtensionLibrariesAsync(null, () => made, _ => throw new InvalidDataException("refused")));

        Assert.ThrowsExactly<ObjectDisposedException>(() => made.Factories);
    }

    [TestMethod]
    public async Task LibrariesTheCallerGives_AreNotMade_AndRunAsTheyAre()
    {
        var made = false;
        IReadOnlyList<LoadedExtensionLibrary> given = new ProbeLibrary().Loaded;
        IReadOnlyList<LoadedExtensionLibrary>? seen = null;

        await BuiltProgram.WithExtensionLibrariesAsync(given, () =>
        {
            made = true;
            return ProbeLibrary.None();
        }, loaded =>
        {
            seen = loaded;
            return Task.FromResult(0);
        });

        Assert.IsFalse(made);
        Assert.AreSame(given, seen);
    }
}
