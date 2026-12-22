using System.Security.Claims;

namespace Authagonal.Server.Services;

/// <summary>
/// Claim types on the principal a SCIM bearer token authenticates as.
/// </summary>
/// <remarks>
/// Named rather than written as literals at both ends, because the producer
/// (<see cref="ScimBearerAuthenticationHandler"/>) and the consumer (the SCIM endpoints' domain check) are in
/// different files and a typo in either would fail OPEN — an unread scope claim is indistinguishable from an
/// unrestricted token.
/// </remarks>
internal static class ScimClaims
{
    /// <summary>One per email domain the authenticating token may provision into.</summary>
    internal const string AllowedEmailDomain = "scim_allowed_email_domain";

    /// <summary>
    /// The organization users provisioned through the authenticating token belong to. Absent when the
    /// token carries no binding, which leaves created users untagged.
    /// </summary>
    internal const string OrganizationId = "scim_organization_id";

    /// <summary>
    /// Present when the credential is confined to <see cref="OrganizationId"/>: a library token minted
    /// organisation-scoped, or an external issuer's token. Without it the organisation only tags users.
    /// </summary>
    internal const string OrganizationScope = "scim_organization_scope";

    /// <summary>The organisation the caller is confined to, or null when it owns by client.</summary>
    internal static string? ScopedOrganizationId(ClaimsPrincipal principal) =>
        principal.HasClaim(c => c.Type == OrganizationScope) && principal.FindFirst(OrganizationId)?.Value is { Length: > 0 } id
            ? id
            : null;

    /// <summary>
    /// The key the caller's groups are owned under and its requests are rate limited by:
    /// <c>organization:{orgId}</c> in organisation scope, so that every credential of one organisation sees the
    /// same groups, and the client id otherwise, which then owns the users it makes too. An organisation's
    /// people are its members and are owned under no key.
    /// </summary>
    internal static string? OwnerKey(ClaimsPrincipal principal) =>
        ScopedOrganizationId(principal) is { } organizationId
            ? OwnerKeyOf(organizationId)
            : principal.FindFirst("client_id")?.Value;

    /// <summary>The key an organisation's own groups are owned under.</summary>
    internal static string OwnerKeyOf(string organizationId) => OrganizationKeyPrefix + organizationId;

    /// <summary>Whether <paramref name="ownerKey"/> is an organisation's, and not a provisioning client's.</summary>
    internal static bool IsOrganizationKey(string? ownerKey) =>
        ownerKey?.StartsWith(OrganizationKeyPrefix, StringComparison.Ordinal) == true;

    private const string OrganizationKeyPrefix = "organization:";
}
