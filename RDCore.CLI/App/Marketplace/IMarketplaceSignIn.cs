namespace RDCore.CLI.App.Marketplace;

/// <summary>
/// Signs in to the marketplace, and out of it. What it answers and what it throws hold no token and no account name; a typed code is given only to be shown.
/// </summary>
internal interface IMarketplaceSignIn
{
    /// <summary>
    /// Whether this system has a protected store to keep a sign-in in. Without one, nothing is kept: a sign-in ends with the command.
    /// </summary>
    Task<bool> CanKeepAsync(CancellationToken token);

    /// <summary>
    /// Signs in through the system's browser.
    /// </summary>
    /// <param name="opening">Called before the browser opens, and not at all where none can.</param>
    /// <param name="token">Ends the wait for the browser: a closed one says nothing.</param>
    /// <returns>Whether the sign-in is kept for the next commands.</returns>
    /// <exception cref="SignInException">Nobody is signed in.</exception>
    Task<bool> WithBrowserAsync(Action opening, CancellationToken token);

    /// <summary>
    /// Signs in with a code the person types in a browser, on any machine.
    /// </summary>
    /// <param name="show">Shows the person the code, and where to type it.</param>
    /// <param name="token">Ends the wait for the person.</param>
    /// <returns>Whether the sign-in is kept for the next commands.</returns>
    /// <exception cref="SignInException">Nobody is signed in.</exception>
    Task<bool> WithCodeAsync(Action<TypedCode> show, CancellationToken token);

    /// <summary>
    /// Removes the sign-in this system keeps, without the network.
    /// </summary>
    SignOutOutcome SignOut();
}

/// <summary>
/// A code to sign in with, as it is shown to the person.
/// </summary>
/// <param name="Address">The page to type the code in.</param>
/// <param name="Code">The code.</param>
/// <param name="ExpiresOn">When the code stops working.</param>
internal sealed record TypedCode(string Address, string Code, DateTimeOffset ExpiresOn);

internal enum SignOutOutcome
{
    SignedOut,
    NobodySignedIn,
    // the system's store does not answer, or still holds the sign-in.
    NotReached,
}

internal enum SignInProblem
{
    NoBrowser,
    Declined,
    CodeExpired,
    NoNetwork,
    Other,
}

// it has no inner exception, whose text can name the account or hold an answer of the service. The code is an error's identifier.
internal sealed class SignInException(SignInProblem problem, string code) : Exception($"{problem} ({code})")
{
    public SignInProblem Problem { get; } = problem;

    public string Code { get; } = code;
}
