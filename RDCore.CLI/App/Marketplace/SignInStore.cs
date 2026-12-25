using System.Diagnostics;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace RDCore.CLI.App.Marketplace;

/// <summary>
/// Where a sign-in is kept between two commands.
/// </summary>
internal interface ISignInStore
{
    /// <summary>
    /// Opens the store; <see langword="false"/> where the system has none that works.
    /// </summary>
    Task<bool> OpenAsync();

    /// <summary>
    /// Has the cache read from the open store, and written to it.
    /// </summary>
    void Attach(ITokenCache cache);

    SignOutOutcome Clear();
}

/// <summary>
/// The store of the system: a file only this user's Windows account can decrypt (DPAPI), the Keychain on macOS, the keyring (libsecret) on Linux. It never
/// falls back to a file in plain text.
/// </summary>
internal sealed class SystemSignInStore : ISignInStore
{
    private const string FileName = "sign-in.bin";
    private const string Service = "ca.rubberduckvba.rdc";

    // the package's own trace source writes its warnings to whatever listens to the process.
    private static readonly TraceSource Silent = new(Service, SourceLevels.Off);

    // on macOS and Linux, the files of this folder are empty: they say when the store changed, and lock it.
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "RDCore", "Marketplace");

    private static readonly StorageCreationProperties Properties = new StorageCreationPropertiesBuilder(FileName, Folder)
        .WithMacKeyChain(Service, "marketplace")
        .WithLinuxKeyring(Service, MsalCacheHelper.LinuxKeyRingDefaultCollection, "RDCore marketplace",
            new("application", "rdc"), new("purpose", "marketplace"))
        .Build();

    private MsalCacheHelper? _open;

    public async Task<bool> OpenAsync()
    {
        try
        {
            var helper = await MsalCacheHelper.CreateAsync(Properties, Silent);
            // writes, reads and removes a value of its own.
            helper.VerifyPersistence();
            _open = helper;
            return true;
        }
        catch (Exception)
        {
            // no libsecret, no session bus, a keyring that stays locked, a folder that can't be written: whatever it is, nothing is kept.
            return false;
        }
    }

    public void Attach(ITokenCache cache)
        => (_open ?? throw new InvalidOperationException("The store is not open.")).RegisterCache(cache);

    public SignOutOutcome Clear()
    {
        try
        {
            using var held = new CrossPlatLock(Path.Combine(Folder, FileName + ".lockfile"));
            var storage = Storage.Create(Properties, Silent);
            if (!MayHoldASignIn(storage))
            {
                return SignOutOutcome.NobodySignedIn;
            }

            storage.Clear();
            // a file that could not be deleted is not an error of the package's.
            return MayHoldASignIn(storage) ? SignOutOutcome.NotReached : SignOutOutcome.SignedOut;
        }
        catch (Exception)
        {
            return SignOutOutcome.NotReached;
        }
    }

    // what can't be read, such as a file encrypted for another account, is removed all the same.
    private static bool MayHoldASignIn(Storage storage)
    {
        try
        {
            return storage.ReadData().Length > 0;
        }
        catch (Exception)
        {
            return true;
        }
    }
}
