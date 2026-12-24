namespace Authagonal.Server.Services;

/// <summary>
/// The email-domain bound on what a SCIM credential may provision, combined from the operator's
/// configuration and from the token.
/// </summary>
/// <remarks>
/// Shared by the SCIM endpoints, which enforce it, and by token minting, which refuses a token it would
/// leave unable to provision anything, so the two cannot disagree about what "overlap" means.
/// </remarks>
internal static class ScimDomainBound
{
    internal static string ConfigurationKey(string clientId) => $"Scim:Clients:{clientId}:AllowedEmailDomains";

    /// <summary>
    /// The domains permitted by both sources, or <c>null</c> when neither sets a bound.
    /// </summary>
    /// <remarks>
    /// An empty list from a SOURCE means that source sets no bound. An empty RESULT is the opposite: both
    /// sources set one and they share no domain, so nothing is permitted. That is why "no bound" is
    /// <c>null</c> here and not an empty list.
    /// </remarks>
    internal static IReadOnlyList<string>? Effective(
        IConfiguration configuration, string? clientId, IReadOnlyList<string> tokenDomains)
    {
        // A credential with no client of its own, as an external issuer's token is, has no configured bound.
        var configured = string.IsNullOrEmpty(clientId)
            ? []
            : configuration.GetSection(ConfigurationKey(clientId)).Get<string[]>() ?? [];

        return (configured.Length, tokenDomains.Count) switch
        {
            (0, 0) => null,
            (0, _) => tokenDomains,
            (_, 0) => configured,
            _ => configured.Intersect(tokenDomains, StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }
}
