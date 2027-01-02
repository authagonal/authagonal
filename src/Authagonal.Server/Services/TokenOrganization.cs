using Authagonal.Protocol;
using Authagonal.Protocol.Services;

namespace Authagonal.Server.Services;

/// <summary>The organisation an access token names, as this server's own answers about the token report it.</summary>
internal static class TokenOrganization
{
    /// <summary>
    /// Whether the person still stands in the organisation the token names, by what token exchange asks of a subject
    /// token. A resolver that does not answer leaves the token's claims as they are, and so does a token that names
    /// no organisation. One the host bound at a token exchange stands as the token says.
    /// </summary>
    public static async Task<bool> StandsAsync(
        IOidcSubjectResolver resolver, string userId, IDictionary<string, object> claims, CancellationToken ct)
    {
        if (!claims.TryGetValue("org_id", out var named) || named is not string { Length: > 0 } organizationId)
            return true;
        // The host bound this one at a token exchange: ending it is the host's, not a membership's.
        if (claims.TryGetValue(ProtocolTokenService.HostBoundOrganizationClaim, out var mark) && mark is true)
            return true;

        var clientId = claims.TryGetValue("client_id", out var client) ? client as string ?? "" : "";
        var scopes = claims.TryGetValue("scope", out var scope)
            ? scope?.ToString()?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? []
            : [];
        var standing = await resolver.ResolveExchangeStandingAsync(
            userId, organizationId, new OidcSubjectResolutionContext(clientId, scopes, []), ct);
        return standing?.OrganizationStands ?? true;
    }
}
