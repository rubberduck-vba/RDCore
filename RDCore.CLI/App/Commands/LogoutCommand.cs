using Microsoft.Extensions.Options;
using RDCore.CLI.App.Marketplace;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The <c>logout</c> verb takes no arguments.
/// </summary>
internal sealed class LogoutOptions;

/// <summary>
/// Removes the marketplace sign-in this system keeps. It needs no network, and no marketplace: a sign-in kept before the settings changed is removed too.
/// </summary>
/// <param name="writer">Where the messages are written.</param>
/// <param name="options">The settings of the console: where the marketplace signs people in.</param>
/// <param name="signIns">Makes what signs out; the Microsoft library's by default.</param>
internal sealed class LogoutCommand(IConsoleMessageWriter writer, IOptions<AppOptions> options, Func<MarketplaceOptions, IMarketplaceSignIn>? signIns = null)
    : CliCommand<LogoutOptions>
{
    public override string Name => CommandNames.LogoutCommand;
    public override string Summary => Resources.Logout_Summary;

    protected override Task<int> ExecuteAsync(LogoutOptions arguments, CancellationToken token)
    {
        var outcome = (signIns ?? MsalMarketplaceSignIn.OnThisSystem)(options.Value.Marketplace).SignOut();
        var (kind, message) = outcome switch
        {
            SignOutOutcome.SignedOut => (MessageKind.Success, Resources.Logout_Done),
            SignOutOutcome.NobodySignedIn => (MessageKind.Information, Resources.Logout_NobodySignedIn),
            _ => (MessageKind.Error, Resources.Logout_NotReached),
        };

        writer.Message(kind, Resources.Logout_Title, message);
        return Task.FromResult(kind == MessageKind.Error ? 1 : 0);
    }
}
