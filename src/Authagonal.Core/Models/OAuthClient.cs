namespace Authagonal.Core.Models;

public sealed record OAuthClient
{
    public string ClientId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string? Description { get; set; }
    public string? ClientUri { get; set; }
    public string? LogoUri { get; set; }
    /// <summary>RP endpoint that starts a fresh login when visited (OIDC third-party initiated
    /// login). Preferred over <see cref="ClientUri"/> as the "back to app" target because the RP
    /// originates a proper authorize flow instead of relying on its middleware.</summary>
    public string? InitiateLoginUri { get; set; }
    /// <summary>Marks this client as the tenant's default application: the "back to app" target
    /// when a user reaches the hosted account pages with no flow context. At most one client may
    /// hold the flag (the admin API clears it from others on write); when no client holds it and
    /// exactly one client has a home URI, that client is the implicit default.</summary>
    public bool IsDefaultApplication { get; set; }
    public bool Enabled { get; set; } = true;
    public List<string> ClientSecretHashes { get; set; } = [];
    public List<string> AllowedGrantTypes { get; set; } = [];
    public List<string> RedirectUris { get; set; } = [];
    public List<string> PostLogoutRedirectUris { get; set; } = [];
    public string? BackChannelLogoutUri { get; set; }
    public bool BackChannelLogoutSessionRequired { get; set; } = true;
    public string? FrontChannelLogoutUri { get; set; }
    public bool FrontChannelLogoutSessionRequired { get; set; } = true;
    public List<string> Audiences { get; set; } = [];

    /// <summary>
    /// True when this client's <see cref="Audiences"/> is a deliberate statement rather than an absence:
    /// the client was created through a surface that accepts audiences, so an empty list means "none"
    /// instead of "never asked".
    /// </summary>
    /// <remarks>
    /// An empty <see cref="Audiences"/> was read as "unset, so allow any resource" at the authorize and
    /// client_credentials paths, because reading it as deny-all would have made RFC 8707 <c>resource</c>
    /// unusable for every client that had no way to declare one — and an MCP client is required by its
    /// spec to name the MCP server as the resource. The consequence was that such a client could name any
    /// absolute URI and receive a tenant-signed token whose <c>aud</c> was that string.
    /// <para>
    /// Every surface that creates a client does accept audiences, so the permissive reading is only needed
    /// for rows that predate this flag. New clients carry it and are held to their declaration: empty means
    /// no <c>resource</c> may be named at all. Existing rows keep the old reading until an operator sets
    /// the flag, which is the migration path — and it only ever tightens, so an update can set it and
    /// never clear it.
    /// </para>
    /// </remarks>
    public bool AudiencesDeclared { get; set; }

    public List<string> AllowedScopes { get; set; } = [];
    public List<string> AllowedCorsOrigins { get; set; } = [];
    public bool RequirePkce { get; set; } = true;
    public bool AllowOfflineAccess { get; set; }
    public bool RequireClientSecret { get; set; } = true;
    public bool AlwaysIncludeUserClaimsInIdToken { get; set; }
    public bool IncludeGroupsInTokens { get; set; }
    public int AccessTokenLifetimeSeconds { get; set; } = 1800;
    public int IdentityTokenLifetimeSeconds { get; set; } = 300;
    public int AuthorizationCodeLifetimeSeconds { get; set; } = 300;
    public int AbsoluteRefreshTokenLifetimeSeconds { get; set; } = 2592000;
    public int SlidingRefreshTokenLifetimeSeconds { get; set; } = 1296000;
    public int DeviceCodeLifetimeSeconds { get; set; } = 300;
    public bool RequirePushedAuthorizationRequests { get; set; }
    public RefreshTokenUsage RefreshTokenUsage { get; set; } = RefreshTokenUsage.OneTime;
    public RefreshTokenExpiration RefreshTokenExpiration { get; set; } = RefreshTokenExpiration.Absolute;
    public bool RequireConsent { get; set; }
    public List<string> ProvisioningApps { get; set; } = [];
    public MfaPolicy MfaPolicy { get; set; } = MfaPolicy.Disabled;

    /// <summary>
    /// The organisations (<see cref="Organization.Id"/>) this client may be used with. Empty — the
    /// default, and what every existing client carries — means unrestricted: the client works for any
    /// organisation, and for a request that selects none at all.
    /// </summary>
    /// <remarks>
    /// Two effects, both at <c>/connect/authorize</c> and again on every refresh. A request whose
    /// selected organisation is not in this list is refused with <c>access_denied</c> rather than
    /// quietly downgraded to no organisation. And a list holding exactly ONE entry selects that
    /// organisation for a request that named none — which is how a per-customer application gets
    /// <c>org_id</c> on its tokens without the relying party sending a parameter at all.
    /// <para>
    /// A list with several entries does not select: the client is limited to those organisations but
    /// must still be told which one, by the <c>organization</c> parameter or by the user's own
    /// default. Choosing for it would be guessing at whose data the token may reach.
    /// </para>
    /// </remarks>
    public List<string> RestrictedToOrganizationIds { get; set; } = [];

    /// <summary>
    /// The <see cref="Models.BrandingSet.Name"/> of the branding its login pages wear, or null for the
    /// tenant's own. It may name a set that does not exist, which serves as though it named none.
    /// </summary>
    public string? BrandingSet { get; set; }

    /// <summary>Inline JWKS document (RFC 7517) holding the client's public signing keys.
    /// Setting this (or <see cref="JwksUri"/>) enables <c>private_key_jwt</c> client
    /// authentication (RFC 7523) — the right credential for agent workloads, where a shared
    /// secret is the weakest link in the delegation chain.</summary>
    public string? JwksJson { get; set; }

    /// <summary>URL the client's JWKS is fetched from (cached ~10 minutes). Alternative to
    /// <see cref="JwksJson"/> for clients that rotate keys; ignored when JwksJson is set.</summary>
    public string? JwksUri { get; set; }

    /// <summary>
    /// True when this registration forces the client to prove who it is: it must present a credential,
    /// and one is registered for it to present.
    /// </summary>
    /// <remarks>
    /// Both halves are load-bearing, which is why this is not just <see cref="RequireClientSecret"/>.
    /// Without the flag, client authentication accepts a bare client_id — the assertion path only runs
    /// when the caller volunteers a <c>client_assertion</c>, so a JWKS alone constrains nobody. Without a
    /// registered secret hash or JWKS there is nothing to verify against, so the flag alone would refuse
    /// every caller rather than authenticate one. Used where an identity assertion about the CLIENT is
    /// what is at stake (the RFC 8693 <c>act</c> chain), not merely its authorization.
    /// </remarks>
    // Derived, never stored: the SQL provider persists this model as a JSON document, and a
    // get-only property would otherwise be written into it as a field that nothing reads back.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsConfidential =>
        RequireClientSecret
        && (ClientSecretHashes.Count > 0
            || !string.IsNullOrWhiteSpace(JwksJson)
            || !string.IsNullOrWhiteSpace(JwksUri));
}

public enum RefreshTokenUsage
{
    ReUse = 0,
    OneTime = 1
}

public enum RefreshTokenExpiration
{
    // Hard cap — every rotation keeps the original issuance window; the refresh token
    // expires at OriginalCreatedAt + AbsoluteRefreshTokenLifetime regardless of activity.
    Absolute = 0,
    // Window extends by SlidingRefreshTokenLifetime on each rotation, capped at
    // OriginalCreatedAt + AbsoluteRefreshTokenLifetime.
    Sliding = 1,
}

public enum MfaPolicy
{
    Disabled = 0,
    Enabled = 1,
    Required = 2
}
