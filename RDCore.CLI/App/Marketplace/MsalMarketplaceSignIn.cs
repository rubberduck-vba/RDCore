using System.ComponentModel;
using System.Net;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;

namespace RDCore.CLI.App.Marketplace;

/// <summary>
/// Signs in with the Microsoft Authentication Library. No other type of <c>rdc</c> but its store names the library's: the library loads when one of the two is
/// made, which only <c>rdc login</c> and <c>rdc logout</c> do.
/// </summary>
/// <param name="options">Where to sign in.</param>
/// <param name="store">Where the sign-in is kept.</param>
/// <param name="http">Reaches the sign-in service; the library's own by default.</param>
/// <param name="browser">Stands for the system's browser; the library opens it by default.</param>
internal sealed class MsalMarketplaceSignIn(MarketplaceOptions options, ISignInStore store, IMsalHttpClientFactory? http = null, ICustomWebUi? browser = null)
    : IMarketplaceSignIn
{
    private bool? _keeps;

    public static IMarketplaceSignIn OnThisSystem(MarketplaceOptions options) => new MsalMarketplaceSignIn(options, new SystemSignInStore());

    // a keyring asks for its password in a window of its own, for as long as it takes: Ctrl+C does not wait for it.
    public async Task<bool> CanKeepAsync(CancellationToken token)
        => _keeps ??= await Task.Run(store.OpenAsync, token).WaitAsync(token);

    public Task<bool> WithBrowserAsync(Action opening, CancellationToken token)
        => SignInAsync(application =>
        {
            if (browser is null && !HasDisplay(application))
            {
                throw new SignInException(SignInProblem.NoBrowser, MsalError.WebviewUnavailable);
            }

            opening();
            var request = application.AcquireTokenInteractive([options.Scope])
                .WithPrompt(Prompt.SelectAccount);
            request = browser is not null
                ? request.WithCustomWebUi(browser)
                : request.WithUseEmbeddedWebView(false).WithSystemWebViewOptions(new SystemWebViewOptions
                {
                    HtmlMessageSuccess = Page(Resources.Login_PageDone),
                    HtmlMessageError = Page(Resources.Login_PageNotDone),
                });
            return request.ExecuteAsync(token);
        }, token);

    public Task<bool> WithCodeAsync(Action<TypedCode> show, CancellationToken token)
        => SignInAsync(application => application
            .AcquireTokenWithDeviceCode([options.Scope], code =>
            {
                show(new TypedCode(code.VerificationUrl, code.UserCode, code.ExpiresOn));
                return Task.CompletedTask;
            })
            .ExecuteAsync(token), token);

    public SignOutOutcome SignOut() => store.Clear();

    private async Task<bool> SignInAsync(Func<IPublicClientApplication, Task<AuthenticationResult>> acquire, CancellationToken token)
    {
        try
        {
            var application = Application();
            var keeps = await CanKeepAsync(token);
            if (keeps)
            {
                store.Attach(application.UserTokenCache);
            }

            var signedIn = (await acquire(application)).Account?.HomeAccountId?.Identifier;
            return keeps && await KeepOnlyAsync(signedIn);
        }
        catch (SignInException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // what the library throws when it is cancelled depends on where it was.
            token.ThrowIfCancellationRequested();
            throw ProblemOf(exception);
        }
    }

    // the library says nothing when it could not write the store, and the application that signed in lists the account from its own memory all the same. So
    // the store is read as the next command will: by an application that remembers nothing. One account at a time: another one is removed once this one is kept.
    private async Task<bool> KeepOnlyAsync(string? signedIn)
    {
        var next = Application();
        store.Attach(next.UserTokenCache);
        var accounts = (await next.GetAccountsAsync()).ToArray();
        var kept = accounts.FirstOrDefault(account => account.HomeAccountId?.Identifier == signedIn);
        if (kept is null || !await WorksAsync(next, kept))
        {
            return false;
        }

        foreach (var other in accounts.Where(account => account != kept))
        {
            await next.RemoveAsync(other);
        }

        return true;
    }

    // the store can hold an earlier sign-in of the same account, which may have ended. The one just made has its token there: the network is not asked.
    private async Task<bool> WorksAsync(IPublicClientApplication application, IAccount account)
    {
        try
        {
            await application.AcquireTokenSilent([options.Scope], account).ExecuteAsync();
            return true;
        }
        catch (Exception)
        {
            // whatever it is, the next command would not be signed in.
            return false;
        }
    }

    // it logs nothing: the library writes to no log it isn't given.
    private IPublicClientApplication Application()
    {
        var builder = PublicClientApplicationBuilder.Create(options.ClientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, options.TenantId)
            .WithRedirectUri("http://localhost");
        return (http is null ? builder : builder.WithHttpClientFactory(http)).Build();
    }

    // the library looks for an X display on Linux, and a Wayland session can have none.
    private static bool HasDisplay(IPublicClientApplication application)
        => application.IsSystemWebViewAvailable
            || (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")));

    // only the identifier of an error is kept: its message can name the account.
    private static SignInException ProblemOf(Exception exception) => exception switch
    {
        MsalException { ErrorCode: MsalError.LinuxXdgOpen } => new(SignInProblem.NoBrowser, MsalError.LinuxXdgOpen),
        MsalException { ErrorCode: MsalError.AccessDenied or MsalError.AuthenticationCanceledError or "authorization_declined" } declined
            => new(SignInProblem.Declined, declined.ErrorCode),
        MsalException { ErrorCode: MsalError.CodeExpired or "expired_token" } expired => new(SignInProblem.CodeExpired, expired.ErrorCode),
        MsalException { ErrorCode: MsalError.RequestTimeout or MsalError.ServiceNotAvailable } unreachable
            => new(SignInProblem.NoNetwork, unreachable.ErrorCode),
        MsalException other => new(SignInProblem.Other, IdentifierOf(other.ErrorCode)),
        HttpRequestException or OperationCanceledException => new(SignInProblem.NoNetwork, exception.GetType().Name),
        Win32Exception => new(SignInProblem.NoBrowser, nameof(Win32Exception)),
        _ => new(SignInProblem.Other, exception.GetType().Name),
    };

    // the identifier comes from outside rdc: only one of a plain shape is shown.
    private static string IdentifierOf(string? code)
        => code is { Length: > 0 and <= 64 } && code.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-') ? code : "unknown_error";

    // the library formats the error's page with the error, which this one leaves out.
    private static string Page(string text)
        => $"<html><head><meta charset=\"utf-8\"><title>rdc</title></head><body><p>{WebUtility.HtmlEncode(text)}</p></body></html>";
}
