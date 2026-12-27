using System.Globalization;
using CommandLine;
using Microsoft.Extensions.Options;
using RDCore.CLI.App.Marketplace;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The parsed <c>login</c> verb arguments.
/// </summary>
internal sealed class LoginOptions
{
    [Option("device", HelpText = nameof(Resources.Login_DeviceHelp), ResourceType = typeof(Resources))]
    public bool Device { get; set; }
}

/// <summary>
/// Signs in to the extension marketplace, through the browser unless <c>--device</c> asks for a code to type.
/// </summary>
/// <param name="writer">Where the messages are written.</param>
/// <param name="options">The settings of the console: where the marketplace signs people in.</param>
/// <param name="signIns">Makes what signs in, only once there is a marketplace to sign in to; the Microsoft library's by default.</param>
/// <param name="browserLimit">How long the browser is waited for; five minutes by default. A closed browser says nothing.</param>
/// <param name="onBreak">Has Ctrl+C call what it is given until it is disposed of; the console's by default.</param>
internal sealed class LoginCommand(IConsoleMessageWriter writer, IOptions<AppOptions> options, Func<MarketplaceOptions, IMarketplaceSignIn>? signIns = null,
    TimeSpan? browserLimit = null, Func<Action, IDisposable>? onBreak = null) : CliCommand<LoginOptions>
{
    private TimeSpan BrowserLimit { get; } = browserLimit ?? TimeSpan.FromMinutes(5);

    public override string Name => CommandNames.LoginCommand;
    public override string Summary => Resources.Login_Summary;

    private static string Title => Resources.Login_Title;

    protected override async Task<int> ExecuteAsync(LoginOptions arguments, CancellationToken token)
    {
        var marketplace = options.Value.Marketplace;
        if (!marketplace.IsConfigured)
        {
            return Fail(Resources.Login_NotAvailable);
        }

        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
        // without a handler of its own, Ctrl+C asks the host to stop, which does not end the command.
        using var breaks = (onBreak ?? (action => new ConsoleBreakHandler(action)))(stopped.Cancel);
        try
        {
            var signIn = (signIns ?? MsalMarketplaceSignIn.OnThisSystem)(marketplace);
            if (!await signIn.CanKeepAsync(stopped.Token))
            {
                writer.Message(MessageKind.Warning, Title, Resources.Login_NoStore);
            }

            var kept = arguments.Device
                ? await signIn.WithCodeAsync(Show, stopped.Token)
                : await signIn.WithBrowserAsync(() =>
                {
                    writer.Message(MessageKind.Information, Title, Resources.Login_Opening);
                    waiting.CancelAfter(BrowserLimit);
                }, waiting.Token);
            if (!kept)
            {
                return Fail(Resources.Login_NotKept);
            }

            writer.Message(MessageKind.Success, Title, Resources.Login_SignedIn);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return Fail(stopped.IsCancellationRequested ? Resources.Login_Cancelled : Resources.Login_TimedOut);
        }
        catch (SignInException problem)
        {
            return Fail(problem.Problem switch
            {
                SignInProblem.NoBrowser => Resources.Login_NoBrowser,
                SignInProblem.Declined => Resources.Login_Declined,
                SignInProblem.CodeExpired => Resources.Login_CodeExpired,
                SignInProblem.NoNetwork => Resources.Login_NoNetwork,
                _ => string.Format(Resources.Login_Failed, problem.Code),
            });
        }
    }

    private void Show(TypedCode typed)
    {
        writer.Message(MessageKind.Warning, Title, Resources.Login_CodeWarning);
        writer.Message(MessageKind.Information, Title, string.Format(Resources.Login_Code, typed.Address, typed.Code,
            typed.ExpiresOn.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)));
    }

    private int Fail(string message)
    {
        writer.Message(MessageKind.Error, Title, message);
        return 1;
    }
}
