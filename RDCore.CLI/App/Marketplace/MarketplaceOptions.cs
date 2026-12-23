namespace RDCore.CLI.App.Marketplace;

/// <summary>
/// Where <c>rdc login</c> signs in: the public identifiers of the marketplace's registration, none of them a secret. They have no default: while one is empty,
/// there is no marketplace to sign in to.
/// </summary>
/// <remarks>
/// Only <c>platform-settings.json</c> sets them. A user's settings, a workspace's and the environment do not, so that none of them sends a sign-in elsewhere.
/// </remarks>
public class MarketplaceOptions
{
    /// <summary>
    /// The identifier of the tenant people sign in to.
    /// </summary>
    public string TenantId { get; init; } = string.Empty;

    /// <summary>
    /// The identifier of <c>rdc</c> in that tenant, a public client.
    /// </summary>
    public string ClientId { get; init; } = string.Empty;

    /// <summary>
    /// The scope of the marketplace's downloads, the one thing <c>rdc</c> asks for.
    /// </summary>
    public string Scope { get; init; } = string.Empty;

    internal bool IsConfigured
        => !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(Scope);
}
