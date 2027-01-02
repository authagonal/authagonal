using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Authagonal.Core.Authority;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Protocol.Services;

public sealed class ProtocolTokenService(
    IGrantStore grantStore,
    IClientStore clientStore,
    IScopeStore scopeStore,
    IKeyManager keyManager,
    ITenantContext tenantContext,
    IOidcSubjectResolver subjectResolver,
    ITokenExchangeSubjectTransformer exchangeTransformer,
    IOptions<AuthagonalProtocolOptions> protocolOptions,
    ILogger<ProtocolTokenService> logger,
    // Agentic seams — optional so hosts without agent storage (and existing manual
    // constructions) keep working; absent means "no client is an agent".
    IAgentProfileStore? agentProfileStore = null,
    IConnectorCatalog? connectorCatalog = null,
    IEnumerable<IAuthHook>? authHooks = null,
    // Optional for the same reason as the seams above (hand-constructed hosts), but wired everywhere
    // real: without it a REVOKED subject_token can still be exchanged for a fresh one.
    IRevokedTokenStore? revokedTokenStore = null,
    // Throttles the approval poll (RFC 8628-style slow_down). AddAuthagonalProtocol registers one, so
    // this is present in every composed host; optional only so a hand-constructed service still works,
    // and a host that registers its own gets that one's scoping (the Server's is per tenant).
    IRateLimiter? rateLimiter = null,
    // Client-credentials host seam (see IClientCredentialsClaimsTransformer). Optional for the same
    // reason as the seams above; AddAuthagonalProtocol registers the no-op default.
    IClientCredentialsClaimsTransformer? clientCredentialsTransformer = null) : IProtocolTokenService
{
    /// <summary>
    /// Process-wide fallback for the approval-poll throttle when the host registers no
    /// <see cref="IRateLimiter"/>. Static because this service is SCOPED: a per-instance limiter would be
    /// a fresh (and therefore always-empty) window on every request, which is a throttle that cannot
    /// throttle.
    /// </summary>
    private static readonly IRateLimiter FallbackPollLimiter = new InProcessRateLimiter();

    private IRateLimiter PollLimiter => rateLimiter ?? FallbackPollLimiter;

    /// <summary>Per-user scope entitlement, re-applied at refresh. Built over the injected scope
    /// store rather than taken from DI so hosts that construct this service by hand keep working.</summary>
    private readonly IScopeRoleGate _scopeRoleGate = new ScopeRoleGate(scopeStore);

    private const int RefreshTokenSizeBytes = 64;

    /// <summary>
    /// How long a grant write that keeps losing to other writers is made again, a refresh's or a revocation's,
    /// before the request is answered as temporarily unavailable. Time rather than a number of attempts: how many
    /// it takes grows with the number of callers on one grant, and how long each takes is the store's.
    /// </summary>
    private static readonly TimeSpan GrantWriteBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// What is left of the reuse grace window, beyond the <c>Retry-After</c>, when a retry's grant write is given up
    /// in time to be sent again: time for the answer to reach the client and the next request to reach the server.
    /// A later answer may still ask for that request while half of this is left, and on a loaded server the two
    /// journeys take seconds.
    /// </summary>
    private static readonly TimeSpan RetryTravelTime = TimeSpan.FromSeconds(4);

    /// <summary>
    /// The clock a refresh is timed by (the reuse grace window, and the time its grant write is given), and a
    /// revocation's claim. A test seam.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    private TimeSpan RefreshTokenReuseGraceWindow =>
        TimeSpan.FromSeconds(protocolOptions.Value.RefreshTokenReuseGraceSeconds);

    private string Issuer => tenantContext.Issuer;
    private IEnumerable<IAuthHook> Hooks => authHooks ?? [];

    /// <summary>
    /// On an exchanged access token whose organization the host's <see cref="ITokenExchangeSubjectTransformer"/> bound:
    /// userinfo and introspection report that organization as the token says, without asking what the person's
    /// membership is. The token exchange alone writes it.
    /// </summary>
    internal const string HostBoundOrganizationClaim = "org_bound_by_host";

    // Protocol-level claims that custom attributes / additional claims must never shadow —
    // even if a scope lists them in UserClaims. Overriding these would let configuration
    // rewrite the OAuth/OIDC contract.
    private static readonly HashSet<string> ReservedClaimNames = new(StringComparer.Ordinal)
    {
        "iss", "sub", "aud", "exp", "nbf", "iat", "jti",
        "scope", "client_id", "nonce", "auth_time", "acr", "amr",
        "roles", "groups", "sid",
        AuthorityClaims.AuthorizationDetails, AuthorityClaims.Actor,

        // org_id is emitted as a first-class claim, but only when the subject actually has an
        // organization — so an account with none left an empty slot that a self-chosen custom
        // attribute could fill, given any scope in the tenant listing org_id in its UserClaims.
        "org_id",

        // The other two organization claims, reserved for exactly the same reason and with a sharper
        // edge: org_id is at least an opaque id, while org_slug is the stable human-readable key a
        // relying party compares against the customer instance it is serving. A user-chosen custom
        // attribute named org_slug, released by any scope listing it, would be that comparison's
        // answer. org_name is presentation, but it is what a consent or account screen renders, so a
        // self-asserted one is a phishing surface rather than an authorization one.
        "org_slug",
        "org_name",

        // Whether the organization is the host's binding, which this server's own answers then take as given.
        HostBoundOrganizationClaim,

        // The marker SAML/OIDC just-in-time provisioning writes to record that an account came from
        // a trusted upstream. Only the federation callbacks may assert it; from user-controlled
        // storage it is a forged provenance claim.
        "federated_connection",
    };

    public async Task<string> CreateAccessTokenAsync(
        OidcSubject? subject,
        OAuthClient client,
        IEnumerable<string> scopes,
        IEnumerable<string>? resources = null,
        string? authorizationDetailsJson = null,
        string? actorJson = null,
        DateTimeOffset? notAfter = null,
        CancellationToken ct = default)
    {
        var minted = await MintAccessTokenAsync(
            subject, client, scopes, resources, authorizationDetailsJson, actorJson, notAfter, ct);
        return minted.Token;
    }

    /// <summary>
    /// The access-token mint, surfacing the <c>jti</c> and expiry the public
    /// <see cref="CreateAccessTokenAsync"/> discards.
    /// </summary>
    /// <remarks>
    /// Callers that also issue a refresh token record these on the refresh grant, so revoking the
    /// refresh token can revoke the access tokens minted under it — a self-contained JWT has no
    /// other kill switch. See <see cref="RefreshTokenData.AccessTokens"/>. The public signature is
    /// left alone because it is shipped surface on <see cref="IProtocolTokenService"/>.
    /// </remarks>
    private async Task<MintedAccessToken> MintAccessTokenAsync(
        OidcSubject? subject,
        OAuthClient client,
        IEnumerable<string> scopes,
        IEnumerable<string>? resources = null,
        string? authorizationDetailsJson = null,
        string? actorJson = null,
        DateTimeOffset? notAfter = null,
        CancellationToken ct = default,
        // Claims a host seam forced onto a SUBJECT-LESS token (the client-credentials transformer).
        // A subject carries its own forced claims in OidcSubject.AdditionalClaims; this is the same
        // mechanism for a mint that has no subject to hang them on. Trailing so the positional
        // callers above stay as they are.
        IReadOnlyDictionary<string, string>? forcedClaims = null,
        bool organizationBoundByHost = false)
    {
        var now = DateTimeOffset.UtcNow;
        var scopeList = scopes.ToList();

        // Last line of defence for the reserved-scope guards, at the one place every path converges.
        //
        // The `scope` claim is a SPACE-DELIMITED string (RFC 6749 §3.3) and every consumer splits it —
        // including the IdentityAdmin policy, which admits any token whose split scope claim contains
        // the administrative scope. Every ingress guard, by contrast, compares whole list ELEMENTS, so
        // a single stored entry "openid authagonal-admin" passed each of them and then flattened back
        // into two scopes right here. Rather than trust that no ingress will ever miss the split again,
        // the emission point refuses to write a scope claim that would parse back into more scopes than
        // it was handed.
        if (AdminScopeReservation.FindMalformedScope(scopeList) is { } malformed)
            throw new TokenRefusedException(
                $"Refusing to mint a token for client '{client.ClientId}': scope entry '{malformed}' is not a " +
                "single scope token. A scope containing whitespace expands into several scopes in the claim.");

        // Version 7: the id begins with the milliseconds of issue, which iat rounds down to the second.
        var jti = Guid.CreateVersion7(now).ToString("N");

        var claims = new Dictionary<string, object>
        {
            ["client_id"] = client.ClientId,
            ["scope"] = string.Join(' ', scopeList),
            ["jti"] = jti,
            ["iat"] = now.ToUnixTimeSeconds()
        };

        if (subject is not null)
        {
            claims["sub"] = subject.SubjectId;

            // Scope-gated, like everything else that leaves here.
            //
            // These two were written unconditionally, immediately above the gated block below — so
            // `scope=openid profile` released the subject's full role and group membership to whatever resource
            // server received the token, while the id_token gated them (:389) and both userinfo endpoints gate
            // them at read time. A client whose AllowedScopes are `openid profile` cannot ask for `roles`, the
            // consent screen never mentions them, and the token carried them anyway.
            //
            // AlwaysIncludeUserClaimsInIdToken is deliberately NOT honoured here — it is an id_token opt-out
            // whose name says so, and letting it widen an access token would release claims to resource
            // servers on a setting that never mentioned them. Same reasoning as the §5.4 block below.
            if (scopeList.Contains(StandardScopes.Roles) && subject.Roles is { Count: > 0 })
                claims["roles"] = subject.Roles.ToArray();

            if (scopeList.Contains(StandardScopes.Groups) && subject.Groups is { Count: > 0 })
                claims["groups"] = subject.Groups.ToArray();

            // The same §5.4 sets the id_token carries, under the same scope gates — because this host's
            // userinfo answers from the access token by design and had nothing to answer with.
            // AlwaysIncludeUserClaimsInIdToken is deliberately NOT honoured here: it is an id_token opt-out
            // whose name says so, and letting it widen an ACCESS token would release claims to resource
            // servers on a setting that never mentioned them.
            AddScopedIdentityClaims(claims, subject, scopeList, always: false);
        }

        // Scope-gated custom attributes — emitted only when a requested scope's UserClaims
        // whitelist releases them. Protocol/reserved claims always win.
        var allowedCustomClaims = await GetAllowedCustomClaimNamesAsync(scopeList, ct);
        if (subject?.CustomAttributes is not null)
        {
            MergeCustomClaims(claims, subject.CustomAttributes, allowedCustomClaims, overwriteExisting: false);
        }

        // Federation claims layered on top — same scope gate, and they FILL GAPS ONLY.
        //
        // These come verbatim from an upstream id_token, filtered by nothing but the protocol-reserved
        // list at the federation callback. They used to overwrite, on the reasoning that they describe
        // the authoritative state of the upstream-issued session — but the values they were overwriting
        // are this server's own: attributes an admin set on the user record, released by a scope this
        // deployment defined. So for any claim name a scope lists in UserClaims, a customer-controlled
        // IdP could restate it about their user and win, and a resource server reading that claim for
        // authorization (a plan, a tier, a department) was taking the upstream's word over the store's.
        // The upstream is authoritative only where this server holds nothing.
        if (subject?.FederationClaims is not null)
        {
            MergeCustomClaims(claims, subject.FederationClaims, allowedCustomClaims, overwriteExisting: false);
        }

        // Ungated additional claims — forced onto the token regardless of scope. Used for
        // bounded-scope tokens where the claim is the whole point (e.g. share-link tokens).
        if (subject?.AdditionalClaims is not null)
        {
            foreach (var (key, value) in subject.AdditionalClaims)
            {
                if (string.IsNullOrEmpty(key)) continue;
                if (ReservedClaimNames.Contains(key)) continue;
                claims[key] = value;
            }
        }

        // The same, for a mint with no subject: what the client-credentials transformer forced. Same
        // reserved-name gate — a host seam asserts context, never protocol.
        if (forcedClaims is not null)
        {
            foreach (var (key, value) in forcedClaims)
            {
                if (string.IsNullOrEmpty(key)) continue;
                if (ReservedClaimNames.Contains(key)) continue;
                claims[key] = value;
            }
        }

        // Agentic claims are first-class and reserved: authorization_details is a JSON array
        // and act a JSON object, so neither can ride the string-valued claim bags — and
        // An AGENT client with no authority claim at all is the same inversion as `[]` below, one step
        // earlier — and it was reachable on three grants.
        //
        // AgentMode was enforced in exactly two places: HandleClientCredentialsAsync refuses a
        // Delegated-only profile, HandleTokenExchangeAsync refuses a Service-mode one. No other mint path
        // consulted IAgentProfileStore, so authorization_code, refresh_token and device_code minted for an
        // agent exactly as for any other client: no authorization_details, no `act` chain, no
        // MaxTokenLifetimeSeconds clamp. AuthorityEvaluator.FromPrincipal returns Unrestricted for zero
        // claims (legacy scope-only compatibility), and AuthoritySet.Permits short-circuits on
        // IsUnrestricted — so the most tightly configured agent yielded the broadest possible token, from a
        // plain authorization_code flow against its own registered redirect URI. The ceiling, the standing
        // consent at /consent/agents, the ask-gate, the act provenance chain and MaxDelegationDepth were all
        // bypassed at once, and `action_policies` has no scope equivalent, so no amount of scope checking at
        // the resource server could recover the approval requirement.
        //
        // Applied HERE rather than at the three handlers because this is the one point every mint converges
        // on — the same reasoning as the reserved-scope guard above and the empty-array guard below. A
        // caller that already computed an authority (the exchange and client-credentials paths) is left
        // alone; this only fills the vacuum.
        //
        // Ask degrades to deny for the same reason it does on client_credentials: these paths have no one to
        // ask and no approval to consume. A ceiling that grants nothing unattended therefore has no safe
        // token to mint, and refusing is the only correct answer — omitting the claim would read as
        // unrestricted, which is the defect.
        if (string.IsNullOrEmpty(authorizationDetailsJson) && agentProfileStore is not null)
        {
            var agentProfile = await agentProfileStore.GetAsync(client.ClientId, ct);
            if (agentProfile is not null)
            {
                var ceiling = await ApplyHighRiskDefaultsAsync(
                    agentProfile.Ceiling, agentProfile.HighRiskDefault, ct);
                var unattended = MapAskPolicies(ceiling, ActionPolicy.Deny);

                if (AuthorityJson.SerializesToNothing(unattended))
                    throw new ProtocolTokenException("unauthorized_client",
                        $"Client '{client.ClientId}' is a registered agent whose ceiling grants nothing "
                        + "without human approval, and this grant has no way to obtain one. Use token "
                        + "exchange (which can park a pending approval), or widen the agent's ceiling.");

                authorizationDetailsJson = AuthorityJson.Serialize(unattended);

                var agentCap = now.AddSeconds(agentProfile.MaxTokenLifetimeSeconds);
                notAfter = notAfter is null
                    ? agentCap
                    : notAfter.Value < agentCap ? notAfter.Value : agentCap;
            }
        }

        // nothing in those bags can shadow them.
        if (!string.IsNullOrEmpty(authorizationDetailsJson))
        {
            using var doc = JsonDocument.Parse(authorizationDetailsJson);

            // The last line of defence, at the one point every mint passes through. An empty array must never
            // be signed: it flattens to zero claims, and zero claims is how AuthorityEvaluator recognises a
            // coarse scope-based token — so `[]` reads as UNRESTRICTED at every resource server, inverting the
            // meaning of the narrowest possible grant. Omitting the claim would read the same way, so there is
            // no safe token to issue here; the callers that can produce this refuse with a protocol error and
            // this exists to catch the next caller that forgets.
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() == 0)
                throw new TokenRefusedException(
                    "Refusing to mint a token with an empty authorization_details array: it evaluates as "
                    + "unrestricted authority. Refuse the request instead — see AuthorityJson.SerializesToNothing.");

            claims[AuthorityClaims.AuthorizationDetails] = doc.RootElement.Clone();
        }
        if (!string.IsNullOrEmpty(actorJson))
        {
            using var doc = JsonDocument.Parse(actorJson);
            claims[AuthorityClaims.Actor] = doc.RootElement.Clone();
        }
        if (organizationBoundByHost)
            claims[HostBoundOrganizationClaim] = true;

        var expires = EffectiveAccessTokenExpiry(subject, client, notAfter, now);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            IssuedAt = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = SigningKeyUnavailableException.Require(keyManager),
            // RFC 9068 §2.1: an OAuth 2.0 access token in JWT form carries typ "at+jwt". Without it every
            // token this server signs had the identical header `typ: JWT` — access tokens, id_tokens and
            // both logout tokens — so nothing downstream could tell them apart by inspection. That is what
            // let an id_token or a back-channel logout token be presented as `subject_token` at
            // /connect/token and exchanged for a live access token. See TokenTypes.AccessTokenJwt.
            TokenType = TokenTypes.AccessTokenJwt,
            Claims = claims
        };

        // RFC 8707 — narrow aud to caller-specified resources when present, otherwise fall
        // back to the client's configured audiences, else client_id.
        var resourceList = resources?.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        if (resourceList is { Count: > 0 })
        {
            claims["aud"] = resourceList.Count == 1 ? (object)resourceList[0] : resourceList.ToArray();
        }
        else if (client.Audiences.Count > 0)
        {
            claims["aud"] = client.Audiences.Count == 1 ? (object)client.Audiences[0] : client.Audiences.ToArray();
        }
        else
        {
            descriptor.Audience = client.ClientId;
        }

        var handler = new JsonWebTokenHandler();
        return new MintedAccessToken(handler.CreateToken(descriptor), jti, now, expires);
    }

    /// <summary>An access token together with the facts needed to revoke it and to describe it.</summary>
    private readonly record struct MintedAccessToken(
        string Token, string Jti, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt)
    {
        /// <summary>
        /// RFC 6749 §5.1 <c>expires_in</c>: the lifetime of THIS token, not the client's configured
        /// ceiling.
        /// </summary>
        /// <remarks>
        /// Measured as <c>exp - iat</c> — the token's own stamped lifetime — rather than against a
        /// later clock read, so an unclamped token reports exactly its configured lifetime instead of
        /// one second less because a few milliseconds elapsed between minting and responding.
        /// </remarks>
        public int ExpiresInSeconds =>
            Math.Max(0, (int)Math.Round((ExpiresAt - IssuedAt).TotalSeconds));
    }

    /// <summary>
    /// The expiry an access token minted now would actually carry: the client's configured lifetime,
    /// clamped by the subject's federated session cap and by any per-issuance ceiling.
    /// </summary>
    /// <remarks>
    /// Public because callers outside the mint need the same answer to report <c>expires_in</c>
    /// honestly. The clamp was applied to the JWT's <c>exp</c> but the response builders all reported
    /// the unclamped <c>client.AccessTokenLifetimeSeconds</c>, so a client whose federated session had
    /// four minutes left was told it held a thirty-minute token — and scheduled its refresh
    /// accordingly, i.e. after the token had already died.
    /// </remarks>
    public static DateTimeOffset EffectiveAccessTokenExpiry(
        OidcSubject? subject, OAuthClient client, DateTimeOffset? notAfter, DateTimeOffset now)
    {
        var expires = now.AddSeconds(client.AccessTokenLifetimeSeconds);
        if (subject?.SessionMaxExpiresAt is { } sessionCap && sessionCap < expires)
            expires = sessionCap;
        if (notAfter is { } issuanceCap && issuanceCap < expires)
            expires = issuanceCap;
        return expires;
    }

    public async Task<string> CreateIdTokenAsync(
        OidcSubject subject,
        OAuthClient client,
        IEnumerable<string> scopes,
        string? nonce = null,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var scopeList = scopes.ToList();

        var claims = new Dictionary<string, object>
        {
            ["sub"] = subject.SubjectId,
            ["iat"] = now.ToUnixTimeSeconds()
        };

        if (!string.IsNullOrEmpty(nonce))
            claims["nonce"] = nonce;

        if (!string.IsNullOrEmpty(subject.SessionId))
            claims["sid"] = subject.SessionId;

        // OIDC Core §2: REQUIRED whenever max_age was requested, and the claim the RP uses to verify
        // its demand was met. Emitted whenever it is known rather than only under max_age, since
        // claims_supported has always advertised it.
        if (subject.AuthTime is { } authTime)
            claims["auth_time"] = authTime.ToUnixTimeSeconds();

        // OIDC Core §5.4 binds each standard claim set to a scope. Both the email and the profile
        // branch used to fire on `openid` as well — and `openid` is mandatory on every OIDC request,
        // so `scope=openid` alone returned email, email_verified, given_name, family_name, name,
        // phone_number and locale. There was no request a client could make that did NOT release
        // them, so the consent screen's scope list described something the token did not honour.
        //
        // AlwaysIncludeUserClaimsInIdToken is the documented opt-out, and honouring it here is what
        // makes it mean anything: it was persisted, seeded and migrated but read nowhere, so
        // operators had a knob that implied this was already gated.
        var always = client.AlwaysIncludeUserClaimsInIdToken;

        AddScopedIdentityClaims(claims, subject, scopeList, always);

        if ((always || scopeList.Contains(StandardScopes.Roles)) && subject.Roles is { Count: > 0 })
            claims["roles"] = subject.Roles.ToArray();

        if ((always || scopeList.Contains(StandardScopes.Groups)) && subject.Groups is { Count: > 0 })
            claims["groups"] = subject.Groups.ToArray();

        var allowedCustomClaims = await GetAllowedCustomClaimNamesAsync(scopeList, ct);
        if (subject.CustomAttributes is not null)
        {
            MergeCustomClaims(claims, subject.CustomAttributes, allowedCustomClaims, overwriteExisting: false);
        }
        // Gap-fill only, exactly as on the access token — see the note there. An upstream id_token
        // must not restate a claim this server derives from its own user store.
        if (subject.FederationClaims is not null)
        {
            MergeCustomClaims(claims, subject.FederationClaims, allowedCustomClaims, overwriteExisting: false);
        }

        // Ungated additional claims ride the id_token too (not just the access token): for an
        // embedded provider federating into a full host, the id_token is the transport the
        // downstream host reads claims from (federated:* capture) — an access-token-only claim
        // like a share-link token would otherwise vanish at the federation boundary.
        if (subject.AdditionalClaims is not null)
        {
            foreach (var (key, value) in subject.AdditionalClaims)
            {
                if (string.IsNullOrEmpty(key)) continue;
                if (ReservedClaimNames.Contains(key)) continue;
                claims[key] = value;
            }
        }

        var expires = now.AddSeconds(client.IdentityTokenLifetimeSeconds);
        if (subject.SessionMaxExpiresAt is { } sessionCap && sessionCap < expires)
            expires = sessionCap;

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = client.ClientId,
            IssuedAt = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = SigningKeyUnavailableException.Require(keyManager),
            Claims = claims
        };

        var handler = new JsonWebTokenHandler();
        return handler.CreateToken(descriptor);
    }

    public Task<string> CreateRefreshTokenAsync(
        OidcSubject subject,
        OAuthClient client,
        IEnumerable<string> scopes,
        IEnumerable<string>? resources = null,
        DateTimeOffset? originalCreatedAt = null,
        CancellationToken ct = default) =>
        CreateRefreshTokenAsync(subject, client, scopes, resources, originalCreatedAt, null, fromDeviceFlow: false, ct);

    /// <inheritdoc />
    public async Task<(string AccessToken, string RefreshToken)> CreateTrackedTokenPairAsync(
        OidcSubject subject,
        OAuthClient client,
        IEnumerable<string> scopes,
        IEnumerable<string>? resources = null,
        CancellationToken ct = default)
    {
        var scopeList = scopes.ToList();
        var accessToken = await MintAccessTokenAsync(subject, client, scopeList, resources, ct: ct);
        var refreshToken = await CreateRefreshTokenAsync(
            subject, client, scopeList, resources, originalCreatedAt: null,
            [new IssuedAccessToken { Jti = accessToken.Jti, ExpiresAt = accessToken.ExpiresAt }], fromDeviceFlow: false, ct);
        return (accessToken.Token, refreshToken);
    }

    /// <summary>
    /// Issues a refresh grant, recording the access tokens that must die with it.
    /// </summary>
    /// <param name="inheritedAccessTokens">The still-live access tokens this family has minted —
    /// the predecessor's surviving set on a rotation, plus the token being issued alongside this
    /// one. Pruned and capped here rather than at the call sites so no caller can forget.</param>
    /// <param name="fromDeviceFlow">See <see cref="RefreshTokenData.FromDeviceFlow"/>. A rotation passes on what
    /// its predecessor says, null included.</param>
    private async Task<string> CreateRefreshTokenAsync(
        OidcSubject subject,
        OAuthClient client,
        IEnumerable<string> scopes,
        IEnumerable<string>? resources,
        DateTimeOffset? originalCreatedAt,
        IEnumerable<IssuedAccessToken>? inheritedAccessTokens,
        bool? fromDeviceFlow,
        CancellationToken ct)
    {
        var handle = GenerateRefreshTokenHandle();
        var now = DateTimeOffset.UtcNow;
        var scopeList = scopes.ToList();

        // Absolute mode: cap measured from original issuance; rotation preserves cap.
        // Sliding: window extends by Sliding on each rotation, capped at absolute.
        var origin = originalCreatedAt ?? now;
        var absoluteCap = origin.AddSeconds(client.AbsoluteRefreshTokenLifetimeSeconds);
        DateTimeOffset expiresAt = client.RefreshTokenExpiration switch
        {
            RefreshTokenExpiration.Sliding =>
                new[] { now.AddSeconds(client.SlidingRefreshTokenLifetimeSeconds), absoluteCap }.Min(),
            _ => absoluteCap,
        };

        // Upstream session cap clamps refresh expiry so tokens can't outlive the federated session.
        if (subject.SessionMaxExpiresAt is { } sessionCap && sessionCap < expiresAt)
            expiresAt = sessionCap;

        var grant = new PersistedGrant
        {
            Key = handle,
            Type = "refresh_token",
            SubjectId = subject.SubjectId,
            ClientId = client.ClientId,
            // Which sign-in session this refresh family belongs to, so ending ONE session can revoke it.
            // Without it, the account page's "Log out other devices" could end the OP cookie and nothing
            // else — grant removal was only expressible as subject-wide, and revoking every session would
            // have logged the user out of the device they chose to keep. Null when the grant has no
            // interactive session behind it, and never matched by a session-scoped removal in that case.
            SessionId = subject.SessionId,
            Issuer = Issuer,
            Data = JsonSerializer.Serialize(new RefreshTokenData
            {
                Scopes = scopeList,
                Resources = resources?.ToList(),
                SubjectId = subject.SubjectId,
                ClientId = client.ClientId,
                CreatedAt = now,
                OriginalCreatedAt = origin,
                SessionMaxExpiresAt = subject.SessionMaxExpiresAt,
                Subject = subject,
                AccessTokens = PruneAccessTokens(inheritedAccessTokens, now),
                FromDeviceFlow = fromDeviceFlow,
            }, ProtocolJsonContext.Default.RefreshTokenData),
            CreatedAt = now,
            ExpiresAt = expiresAt,
        };

        await grantStore.StoreAsync(grant, ct);

        return handle;
    }

    public async Task<TokenResponse> HandleAuthorizationCodeAsync(
        string code,
        string clientId,
        string redirectUri,
        string codeVerifier,
        CancellationToken ct = default)
    {
        var grant = await grantStore.GetAsync(code, ct);
        if (grant is null || grant.Type != "authorization_code")
            throw new TokenRefusedException("Invalid authorization code");

        // Single-use, with the row KEPT and marked consumed rather than deleted.
        //
        // TryConsumeAsync deleted it, which made a sequential replay indistinguishable from a bogus
        // code: the second request found nothing and answered "invalid", so the server never learned
        // that a code it had issued was being presented twice. That is the one signal RFC 6749 §4.1.2
        // asks it to act on — "deny the request and SHOULD revoke ... all tokens previously issued
        // based on that authorization code" — and it was being thrown away. Refresh tokens have kept
        // a consumed marker for exactly this reason; codes now do too, and the row expires on its own
        // schedule as before.
        async Task RevokeForReplayAsync()
        {
            if (grant.SubjectId is null) return;

            logger.LogError(
                "Authorization code replay detected. Revoking tokens for the pair. Client: {ClientId}, Subject: {SubjectId}",
                grant.ClientId, grant.SubjectId);

            await GrantRevocation.RevokeClientGrantsAsync(
                grantStore, revokedTokenStore, grant.SubjectId, grant.ClientId,
                PersistedGrantTypes.SessionBound, logger, ct);
        }

        if (grant.ConsumedAt is not null)
        {
            await RevokeForReplayAsync();
            throw new TokenRefusedException("Authorization code has already been used");
        }

        // Before the consume: a node that cannot sign must leave the code redeemable.
        SigningKeyUnavailableException.Require(keyManager);

        grant.Key = code;
        grant.ConsumedAt = DateTimeOffset.UtcNow;

        // Conditional, so two concurrent redemptions cannot both win — the loser is a replay too.
        if (!await grantStore.TryMarkConsumedAsync(grant, ct))
        {
            await RevokeForReplayAsync();
            throw new TokenRefusedException("Authorization code has already been used");
        }

        if (grant.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new TokenRefusedException("Authorization code has expired");

        var authCode = JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.ProtocolAuthorizationCode)
            ?? throw new TokenRefusedException("Failed to deserialize authorization code");

        if (!string.Equals(authCode.ClientId, clientId, StringComparison.Ordinal))
            throw new TokenRefusedException("Client ID mismatch");

        if (!string.Equals(authCode.RedirectUri, redirectUri, StringComparison.Ordinal))
            throw new TokenRefusedException("Redirect URI mismatch");

        var client = await clientStore.GetAsync(clientId, ct)
            ?? throw new TokenRefusedException($"Client '{clientId}' not found");

        if (client.RequirePkce && string.IsNullOrEmpty(authCode.CodeChallenge))
            throw new TokenRefusedException("PKCE is required for this client but no code_challenge was present");

        if (!string.IsNullOrEmpty(authCode.CodeChallenge))
        {
            // No `?? "plain"` fallback: RFC 7636 makes a missing method mean plain, and plain is not
            // accepted, so a challenge stored without one must fail rather than quietly downgrade.
            if (!PkceValidator.ValidateCodeVerifier(codeVerifier, authCode.CodeChallenge, authCode.CodeChallengeMethod))
                throw new TokenRefusedException("PKCE validation failed");
        }

        var subject = authCode.Subject;

        await RunIssuanceGateAsync(
            clientId, subject, GrantTypes.AuthorizationCode, authCode.Scopes, ct);

        var accessToken = await MintAccessTokenAsync(subject, client, authCode.Scopes, authCode.Resources, ct: ct);

        string? idToken = null;
        if (authCode.Scopes.Contains(StandardScopes.OpenId))
        {
            idToken = await CreateIdTokenAsync(subject, client, authCode.Scopes, authCode.Nonce, ct);
        }

        string? refreshToken = null;
        if (authCode.Scopes.Contains(StandardScopes.OfflineAccess) && client.AllowOfflineAccess)
        {
            // The access token just minted is recorded on the refresh grant, so revoking the refresh
            // token revokes it too rather than leaving it live for its full lifetime.
            refreshToken = await CreateRefreshTokenAsync(
                subject, client, authCode.Scopes, authCode.Resources, null,
                [new IssuedAccessToken { Jti = accessToken.Jti, ExpiresAt = accessToken.ExpiresAt }], fromDeviceFlow: false, ct);
        }

        logger.LogInformation(
            "Authorization code exchanged for tokens. Client: {ClientId}, Subject: {SubjectId}",
            clientId, subject.SubjectId);

        return new TokenResponse
        {
            AccessToken = accessToken.Token,
            // RFC 6749 §5.1: the lifetime of this token. Reporting the configured ceiling instead
            // overstated it whenever a federated session cap clamped the JWT's own exp.
            ExpiresIn = accessToken.ExpiresInSeconds,
            IdToken = idToken,
            RefreshToken = refreshToken,
            Scope = string.Join(' ', authCode.Scopes)
        };
    }

    public Task<TokenResponse> HandleRefreshTokenAsync(
        string refreshToken,
        string clientId,
        IEnumerable<string>? resources = null,
        CancellationToken ct = default) =>
        // The reuse grace window is judged on when the request arrived. Judged once the grant has been read, a
        // retry that came inside it is read as replay because the store was slow.
        RedeemRefreshTokenAsync(refreshToken, clientId, resources, arrived: Clock.GetUtcNow(), ct);

    /// <summary>
    /// <see cref="HandleRefreshTokenAsync"/> for a request that <paramref name="arrived"/> before now: the server's
    /// token endpoint reads the grant and the account first, and that time is not counted against the reuse window.
    /// </summary>
    internal async Task<TokenResponse> RedeemRefreshTokenAsync(
        string refreshToken,
        string clientId,
        IEnumerable<string>? resources,
        DateTimeOffset arrived,
        CancellationToken ct)
    {
        var grant = await grantStore.GetAsync(refreshToken, ct);
        if (grant is null || grant.Type != "refresh_token")
            throw new TokenRefusedException("Invalid refresh token");

        if (!string.Equals(grant.ClientId, clientId, StringComparison.Ordinal))
            throw new TokenRefusedException("Client ID mismatch for refresh token");

        var now = Clock.GetUtcNow();

        if (grant.ExpiresAt <= now)
            throw new TokenRefusedException("Refresh token has expired");

        var data = JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.RefreshTokenData)
            ?? throw new TokenRefusedException("Failed to deserialize refresh token data");

        // Claimed by a revocation rather than rotated, so presenting it is not replay: this chain is ending
        // and the subject's other sign-ins stay as they are.
        if (data.Revoked)
            throw new TokenRefusedException("Refresh token has been revoked");

        // Replay handling — reuse inside grace window replays the successor idempotently,
        // reuse outside it (or of a missing successor) revokes the whole family.
        if (grant.ConsumedAt.HasValue)
        {
            if (RefreshTokenReuseGraceWindow > TimeSpan.Zero && !string.IsNullOrEmpty(data.SuccessorKey))
            {
                var successor = await grantStore.GetAsync(data.SuccessorKey, ct);
                var windowEnds = ReuseWindowEnds(
                    grant.ConsumedAt.Value + RefreshTokenReuseGraceWindow, successor, refreshToken);
                if (arrived <= windowEnds)
                {
                    if (successor is not null &&
                        successor.Type == "refresh_token" &&
                        !successor.ConsumedAt.HasValue &&
                        successor.ExpiresAt > now &&
                        // Null means the successor was consumed or revoked underneath us, which puts this
                        // presentation outside the grace window after all — fall through to replay handling.
                        await ReissueFromSuccessorAsync(
                            successor, data.SuccessorKey, refreshToken, windowEnds, resources, ct) is { } reissued)
                    {
                        return reissued;
                    }

                    // A successor that a revocation has claimed is not evidence of replay either.
                    if (await grantStore.GetAsync(data.SuccessorKey, ct) is { } claimed
                        && ReadRefreshTokenData(claimed)?.Revoked == true)
                        throw new TokenRefusedException("Refresh token has been revoked");
                }
            }

            logger.LogError(
                "Refresh token replay detected! Revoking all tokens for subject. Client: {ClientId}, Subject: {SubjectId}",
                clientId, grant.SubjectId);

            await RevokeRotationFamilyAsync(grant, ct);

            throw new TokenRefusedException("Refresh token has been revoked (replay detected)");
        }

        var client = await clientStore.GetAsync(clientId, ct)
            ?? throw new TokenRefusedException($"Client '{clientId}' not found");

        // Re-engage the host's subject resolver so it can re-check session validity
        // (deactivation, revoked share links, role changes, etc.).
        var context = new OidcSubjectResolutionContext(clientId, data.Scopes, data.Resources ?? []);
        var resolved = await subjectResolver.ResolveRefreshAsync(data.Subject, context, ct);

        OidcSubject freshSubject = resolved switch
        {
            OidcSubjectResult.Allowed a => a.Subject,
            OidcSubjectResult.Rejected r => throw new TokenRefusedException(
                $"Subject resolver rejected refresh: {r.Reason}{(r.Description is null ? "" : $" ({r.Description})")}"),
            _ => throw new InvalidOperationException("Unknown subject resolver result"),
        };

        // A resolver that builds its subject anew may not know the note of when the address was last proven. The grant
        // keeps the one it had: without it the chain would read as from before any proof.
        if (freshSubject.AddressProvenAt is null)
            freshSubject = freshSubject with { AddressProvenAt = data.Subject.AddressProvenAt };

        // Nor how the session signed in: without it, a token an administrator minted would lose the mark that says so.
        if (freshSubject.SignInMethod is null)
            freshSubject = freshSubject with { SignInMethod = data.Subject.SignInMethod };

        // Re-apply per-user scope entitlement against the FRESHLY resolved roles. This is where
        // revoking a role actually takes effect: the grant still records the scopes approved at
        // authorize, so without this a refresh chain would keep re-minting a gated scope for as long
        // as the refresh token lived. Dropping to nothing ends the chain rather than issuing an empty
        // token the client cannot use.
        var entitledScopes = await _scopeRoleGate.FilterAsync(data.Scopes, freshSubject.Roles, ct);
        if (entitledScopes.Count < data.Scopes.Count)
        {
            if (entitledScopes.Count == 0)
                throw new TokenRefusedException(
                    "The subject is no longer entitled to any of this grant's scopes");

            logger.LogInformation("Dropping role-gated scopes on refresh for {SubjectId} on client {ClientId}: {Dropped}",
                grant.SubjectId, clientId, string.Join(',', data.Scopes.Except(entitledScopes, StringComparer.Ordinal)));

            data.Scopes = [.. entitledScopes];
        }

        // And re-apply the CLIENT's own AllowedScopes, which this path never re-checked.
        //
        // The per-user role gate above is the same idea one level down — "this is where revoking a role
        // actually takes effect" — and the client-level equivalent was missing, so removing a scope from a
        // client was not a way to stop that client using it. Responding to an incident by PUTting
        // /api/v1/clients/{id} without `billing.write` refused every NEW authorization request naming it while
        // every existing refresh chain kept re-minting it, for as long as the absolute refresh lifetime allowed
        // — 30 days on the defaults. The operator is told the permission is gone and the tokens say otherwise.
        //
        // Dropped rather than refused, exactly as the role gate does, so a client that lost one scope keeps
        // working with the rest; dropping to nothing ends the chain.
        var clientAllowedScopes = new HashSet<string>(client.AllowedScopes, StringComparer.Ordinal);
        if (data.Scopes.Any(sc => !clientAllowedScopes.Contains(sc)))
        {
            var stillAllowed = data.Scopes.Where(clientAllowedScopes.Contains).ToList();

            if (stillAllowed.Count == 0)
                throw new TokenRefusedException(
                    "This client is no longer allowed any of this grant's scopes");

            logger.LogInformation(
                "Dropping scopes no longer allowed for client {ClientId} on refresh for {SubjectId}: {Dropped}",
                clientId, grant.SubjectId,
                string.Join(',', data.Scopes.Except(stillAllowed, StringComparer.Ordinal)));

            data.Scopes = stillAllowed;
        }

        // RFC 8707: refresh-time resources must be a subset of the original grant's resources
        // (or client.Audiences if none recorded).
        var requestedResources = resources?.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        List<string>? tokenResources;
        if (requestedResources is { Count: > 0 })
        {
            var allowed = data.Resources is { Count: > 0 } ? data.Resources : client.Audiences;
            foreach (var r in requestedResources)
            {
                if (!allowed.Contains(r, StringComparer.Ordinal))
                    throw new TokenRefusedException($"Resource '{r}' is not permitted for this refresh token");
            }
            tokenResources = requestedResources;
        }
        else
        {
            tokenResources = data.Resources;
        }

        // Before the mint and before the rotation, so a veto leaves the presented refresh token
        // unconsumed and the family intact: the host refused THIS issuance, which is not the same as
        // ending the session.
        await RunIssuanceGateAsync(
            clientId, freshSubject, GrantTypes.RefreshToken, data.Scopes, ct);

        // Minted before the successor so the successor grant can record its jti: the successor is the
        // live refresh token from here on, so it is the one whose revocation must kill this access
        // token. Losing the consume race below discards both, and the orphan successor holding the
        // jti expires with it — the token is never returned to any caller.
        var accessToken = await MintAccessTokenAsync(freshSubject, client, data.Scopes, tokenResources, ct: ct);

        // Signed with it, before the presented token is spent: a cached key can expire between the two, and a 503
        // answered after the consume sends the client back with a token already used.
        var idToken = data.Scopes.Contains(StandardScopes.OpenId)
            ? await CreateIdTokenAsync(freshSubject, client, data.Scopes, ct: ct)
            : null;

        // ReUse clients keep their refresh token; only OneTime clients rotate.
        //
        // RefreshTokenUsage was persisted, seeded, migrated and documented — and read nowhere, so
        // every client got OneTime regardless. For a client configured ReUse that is worse than
        // ignoring a preference: its second, entirely normal refresh presents the same token again,
        // which strict rotation reads as REPLAY and answers by revoking the user's whole grant
        // family. An operator's explicit configuration therefore produced a sign-out.
        if (client.RefreshTokenUsage == RefreshTokenUsage.ReUse)
        {
            logger.LogInformation(
                "Refresh token reused (client is configured ReUse). Client: {ClientId}, Subject: {SubjectId}",
                clientId, data.SubjectId);

            // Record the jti on the grant that governs it, exactly as every other issuance path does.
            //
            // An access token is a self-contained ES256 JWT with no reference mode, so the ONLY way to kill
            // one before its exp is an IRevokedTokenStore entry keyed by jti — and RefreshTokenData.AccessTokens
            // is where RevokeRefreshTokenAsync and GrantRevocation.RevokeClientGrantsAsync look to find them.
            // The authorization-code path passes the fresh jti into CreateRefreshTokenAsync, the rotation path
            // carries the predecessor's list forward plus the new one, the device path does it, and the
            // grace-window path appends it with an explicit write whose comment says exactly why. This branch
            // did not. So for a client configured ReUse — whose refresh token never rotates, and which
            // therefore accumulates every access token it will ever mint under one grant — revoking the
            // refresh token killed nothing: every access token issued against it stayed valid to its own exp.
            var issued = new IssuedAccessToken { Jti = accessToken.Jti, ExpiresAt = accessToken.ExpiresAt };

            // The scopes this answer is for: those the client and the subject are still allowed, whatever the
            // stored grant says. A write made again starts from a fresh read of the grant, which still names
            // every scope it was given.
            var scopes = data.Scopes;

            // Written only while the row is unconsumed and as it was read (PersistedGrant.Version), so that a
            // grant revoked or consumed since is not written back, and a concurrent refresh of this token cannot
            // drop the access token this one records, nor this one drop its. A write lost while the grant is
            // still live is made again on top of a fresh read. The access token leaves only once it is recorded.
            var writingSince = Clock.GetTimestamp();
            for (var losses = 1; ; losses++)
            {
                data.Scopes = scopes;
                data.AccessTokens = PruneAccessTokens([.. data.AccessTokens ?? [], issued], now);
                // Grants read back from storage carry no Key — only its hash is persisted — so it has to be
                // re-set before writing. See the rotation note below.
                grant.Key = refreshToken;
                grant.Data = JsonSerializer.Serialize(data, ProtocolJsonContext.Default.RefreshTokenData);
                if (await grantStore.TryUpdateDataIfUnconsumedAsync(grant, ct))
                    break;

                await DelayBeforeRewriteAsync(losses, ct);
                grant = await grantStore.GetAsync(refreshToken, ct);
                if (grant is null || grant.ConsumedAt.HasValue)
                    throw new TokenRefusedException("Refresh token has been revoked");

                ThrowIfGrantWriteTimeSpent(writingSince, clientId, GrantWriteBudget);

                data = JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.RefreshTokenData)
                    ?? throw new TokenRefusedException("Failed to deserialize refresh token data");
            }

            return new TokenResponse
            {
                AccessToken = accessToken.Token,
                ExpiresIn = accessToken.ExpiresInSeconds,
                IdToken = idToken,
                RefreshToken = refreshToken,
                Scope = string.Join(' ', scopes),
            };
        }

        // Rotation: issue successor, mark old consumed with successor key recorded.
        var originalCreatedAt = data.OriginalCreatedAt ?? data.CreatedAt;
        var newRefreshToken = await CreateRefreshTokenAsync(
            freshSubject, client, data.Scopes, data.Resources, originalCreatedAt,
            // The predecessor's surviving access tokens carry forward, so a revocation after several
            // rotations still reaches every token of this family that is genuinely still live.
            [.. data.AccessTokens ?? [], new IssuedAccessToken { Jti = accessToken.Jti, ExpiresAt = accessToken.ExpiresAt }],
            data.FromDeviceFlow, ct);

        data.SuccessorKey = newRefreshToken;
        // GetAsync returns Key empty (the raw handle is never persisted — only its hash is the
        // partition key), so it MUST be re-set before the store re-hashes it. An empty key writes
        // the consumed-marker to the SHA-256("") partition instead of the real row, which silently
        // disables rotation: the old token replays forever and replay revocation never fires.
        grant.Key = refreshToken;
        grant.ConsumedAt = now;
        grant.Data = JsonSerializer.Serialize(data, ProtocolJsonContext.Default.RefreshTokenData);

        // Atomic rotation (F32): only ONE concurrent redemption of this refresh token may consume it.
        // Two requests whose reads both saw ConsumedAt==null (a window spanning the resolve + client
        // lookup + successor mint) would otherwise both write a consumed marker and both mint valid
        // successors, and neither would enter replay revocation — defeating strict rotation. The
        // ETag-conditional mark lets exactly one win; the loser abandons its just-minted (orphan,
        // soon-expiring) successor and re-evaluates through the replay/grace path below, which either
        // serves the winner's successor (concurrent double-submit within the grace window) or revokes
        // the family (a genuine stolen-token replay).
        var consumed = await grantStore.TryMarkConsumedAsync(grant, ct);
        if (!consumed)
        {
            logger.LogWarning(
                "Refresh-token rotation lost the consume race; re-evaluating as replay/grace. Client: {ClientId}, Subject: {SubjectId}",
                clientId, grant.SubjectId);
            return await RedeemRefreshTokenAsync(refreshToken, clientId, resources, arrived, ct);
        }

        logger.LogInformation(
            "Refresh token rotated. Client: {ClientId}, Subject: {SubjectId}",
            clientId, data.SubjectId);

        return new TokenResponse
        {
            AccessToken = accessToken.Token,
            // RFC 6749 §5.1: the lifetime of this token. Reporting the configured ceiling instead
            // overstated it whenever a federated session cap clamped the JWT's own exp.
            ExpiresIn = accessToken.ExpiresInSeconds,
            IdToken = idToken,
            RefreshToken = newRefreshToken,
            Scope = string.Join(' ', data.Scopes)
        };
    }

    /// <summary>
    /// Waits for a random time before a lost grant write is made again, under a ceiling that doubles with each
    /// loss up to a quarter of a second, so that the callers who lost together spread out instead of all coming
    /// back to lose together again.
    /// </summary>
    private Task DelayBeforeRewriteAsync(int losses, CancellationToken ct)
        => Task.Delay(TimeSpan.FromMilliseconds(
            Random.Shared.Next(1, Math.Min(5 << Math.Min(losses, 6), 250) + 1)), Clock, ct);

    /// <summary>
    /// Gives up on a refresh's grant write once <paramref name="budget"/> has passed. Temporary, not
    /// <c>invalid_grant</c>: the grant is good, and a client told otherwise would discard it.
    /// </summary>
    private void ThrowIfGrantWriteTimeSpent(long writingSince, string clientId, TimeSpan budget)
    {
        if (Clock.GetElapsedTime(writingSince) < budget)
            return;

        logger.LogWarning(
            "A refresh token grant of client {ClientId} could not be written in {Seconds:0.#}s of trying; answering "
            + "temporarily_unavailable. No access token was issued.",
            clientId, budget.TotalSeconds);
        throw new GrantBusyException("The refresh token could not be used just now. Send the request again.");
    }

    /// <summary>
    /// What a grace-window retry is told when there is no key to sign with. The token it presents is spent, so like
    /// a busy grant it is asked to come back only while the window will still be open then: after the usual wait if
    /// that fits, else after the shorter one. Where neither does, the window is run on, once, far enough for the
    /// shorter one: the retry came in time and only a key was missing.
    /// </summary>
    private async Task<Exception> NoKeyForARetryAsync(
        SigningKeyUnavailableException ex, DateTimeOffset windowEnds, string successorKey, string spentToken,
        string clientId, CancellationToken ct)
    {
        var left = windowEnds - Clock.GetUtcNow();
        if (left > ex.RetryAfter + RetryTravelTime / 2)
            return ex;
        if (left > GrantBusyException.RetryAfter + RetryTravelTime / 2)
            return ex.Asking(GrantBusyException.RetryAfter);

        if (await RunOnReuseWindowAsync(successorKey, spentToken, clientId, ct) is { } until
            && until - Clock.GetUtcNow() > GrantBusyException.RetryAfter + RetryTravelTime / 2)
            return ex.Asking(GrantBusyException.RetryAfter);

        logger.LogWarning(ex,
            "Grace-window retry for client {ClientId} could not be signed and the window ends too soon for another; "
            + "answering invalid_grant. No access token was issued and nothing was revoked.",
            clientId);
        return new TokenRefusedException("The refresh token could not be used in time. Sign in again.");
    }

    /// <summary>
    /// Records on a spent token's successor that its reuse grace window runs long enough for one more retry. Returns
    /// the end recorded, by this call or an earlier one, which stands: a window is run on once. Null when nothing
    /// could be recorded, the successor having been used or revoked, or the store refusing the write.
    /// </summary>
    private async Task<DateTimeOffset?> RunOnReuseWindowAsync(
        string successorKey, string spentToken, string clientId, CancellationToken ct)
    {
        var spent = HandleHash(spentToken);
        try
        {
            // Retries of one token can all arrive at once, and each write lost is read again: the first recorded
            // is every other's answer.
            for (var losses = 1; losses <= 3; losses++)
            {
                var successor = await grantStore.GetAsync(successorKey, ct);
                if (successor is not { Type: "refresh_token", ConsumedAt: null }
                    || ReadRefreshTokenData(successor) is not { Revoked: false } data)
                    return null;
                if (data.RetryExtendedFor == spent)
                    return data.RetryExtendedUntil;

                data.RetryExtendedFor = spent;
                data.RetryExtendedUntil = Clock.GetUtcNow() + GrantBusyException.RetryAfter + RetryTravelTime;
                successor.Key = successorKey;
                successor.Data = JsonSerializer.Serialize(data, ProtocolJsonContext.Default.RefreshTokenData);
                if (await grantStore.TryUpdateDataIfUnconsumedAsync(successor, ct))
                    return data.RetryExtendedUntil;

                await DelayBeforeRewriteAsync(losses, ct);
            }
        }
        // A store's own timeout arrives as a cancellation too; only this request's is let through.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "The reuse grace window of a refresh token of client {ClientId} could not be recorded as run on",
                clientId);
        }

        return null;
    }

    /// <summary>
    /// When the reuse grace window of a spent token ends: at its own time, or at the later one its successor records
    /// for it (<see cref="RefreshTokenData.RetryExtendedUntil"/>).
    /// </summary>
    private static DateTimeOffset ReuseWindowEnds(DateTimeOffset own, PersistedGrant? successor, string spentToken) =>
        successor is not null
        && ReadRefreshTokenData(successor) is { RetryExtendedFor: { } spent, RetryExtendedUntil: { } until }
        && until > own
        && spent == HandleHash(spentToken)
            ? until
            : own;

    private static string HandleHash(string handle) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(handle)));

    /// <summary>
    /// Serves a retry from the successor of an already-consumed refresh token, or null when it cannot.
    /// </summary>
    /// <remarks>
    /// Null means the successor was consumed or revoked while this retry was being served, so the caller must
    /// fall through to replay handling: at that point this presentation of the OLD token really is out of the
    /// safe window — either the legitimate client has moved on past the successor too, or the family is
    /// already being revoked — and both are what the replay branch is for.
    /// </remarks>
    private async Task<TokenResponse?> ReissueFromSuccessorAsync(
        PersistedGrant successor,
        string successorKey, // successor.Key is empty on grants read back from storage
        string spentToken, // the one this retry presents
        DateTimeOffset windowEnds, // of the reuse grace window this retry came inside
        IEnumerable<string>? resources,
        CancellationToken ct)
    {
        var data = JsonSerializer.Deserialize(successor.Data, ProtocolJsonContext.Default.RefreshTokenData)
            ?? throw new TokenRefusedException("Failed to deserialize successor refresh token data");

        var client = await clientStore.GetAsync(successor.ClientId, ct)
            ?? throw new TokenRefusedException($"Client '{successor.ClientId}' not found");

        var requestedResources = resources?.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        List<string>? tokenResources;
        if (requestedResources is { Count: > 0 })
        {
            var allowed = data.Resources is { Count: > 0 } ? data.Resources : client.Audiences;
            foreach (var r in requestedResources)
            {
                if (!allowed.Contains(r, StringComparer.Ordinal))
                    throw new TokenRefusedException($"Resource '{r}' is not permitted for this refresh token");
            }
            tokenResources = requestedResources;
        }
        else
        {
            tokenResources = data.Resources;
        }

        // Re-derive the subject and re-apply the role gate, as the normal rotation path does.
        //
        // This minted from `data.Subject` — the snapshot frozen at the last rotation — so for the length of the
        // grace window (RefreshTokenReuseGraceSeconds, 30 by default) a retry received a token built from
        // authorization facts that may already be stale: a deactivated account, a revoked role, an upstream
        // session the IdP has ended. The normal path re-reads the user store on every refresh precisely to stop
        // that, and the grace path is the one place a refresh does not.
        //
        // The successor grant itself is still replayed — that is what makes the retry idempotent and what the
        // window exists for. Only the SUBJECT is refreshed. A subject that can no longer be resolved returns
        // null, which drops the caller through to replay handling rather than serving a token for an account
        // that is gone.
        var graceContext = new OidcSubjectResolutionContext(
            successor.ClientId, data.Scopes, data.Resources ?? []);
        var graceSubject = subjectResolver is null
            ? data.Subject
            : await subjectResolver.ResolveRefreshAsync(data.Subject, graceContext, ct) switch
            {
                OidcSubjectResult.Allowed allowed => allowed.Subject,
                // A rejection marked KeepsGrant refuses this retry with invalid_grant and revokes nothing, so
                // the grant survives and refreshes again once whatever the resolver refused on is put back. Any
                // other rejection falls through to replay handling.
                OidcSubjectResult.Rejected { KeepsGrant: true } r => throw new TokenRefusedException(
                    $"Subject resolver rejected refresh: {r.Reason}{(r.Description is null ? "" : $" ({r.Description})")}"),
                _ => null,
            };

        if (graceSubject is null)
        {
            logger.LogWarning(
                "Grace-window retry for client {ClientId} refused: the subject could no longer be resolved "
                + "(deactivated, or the upstream session ended).", successor.ClientId);
            return null;
        }

        var graceScopes = data.Scopes;
        var graceEntitled = await _scopeRoleGate.FilterAsync(graceScopes, graceSubject.Roles, ct);
        if (graceEntitled.Count < graceScopes.Count)
        {
            // Refused as an ordinary refresh is: the roles changed, and nothing says the token was replayed.
            if (graceEntitled.Count == 0)
                throw new TokenRefusedException("The subject is no longer entitled to any of this grant's scopes");

            graceScopes = [.. graceEntitled];
        }

        // And the client's own AllowedScopes, as the rotation path does and for the same reason. With none left
        // the retry is refused rather than left to replay handling: the client lost its scopes, and nothing says
        // the token was replayed.
        var graceAllowed = graceScopes.Where(client.AllowedScopes.Contains).ToList();
        if (graceAllowed.Count < graceScopes.Count)
        {
            if (graceAllowed.Count == 0)
                throw new TokenRefusedException("This client is no longer allowed any of this grant's scopes");

            graceScopes = graceAllowed;
        }

        // The host's gate, asked as before any other refresh. A refusal records no token and leaves the successor
        // as it is.
        await RunIssuanceGateAsync(
            successor.ClientId, graceSubject, GrantTypes.RefreshToken, graceScopes, ct);

        // Both signed before anything is written, so that a key missing for either is answered the same way. The
        // id_token carries the refreshed subject and the gated scope set, not the frozen snapshot — otherwise it
        // would carry claims the access token beside it no longer does.
        MintedAccessToken accessToken;
        string? idToken = null;
        try
        {
            accessToken = await MintAccessTokenAsync(graceSubject, client, graceScopes, tokenResources, ct: ct);
            if (graceScopes.Contains(StandardScopes.OpenId))
                idToken = await CreateIdTokenAsync(graceSubject, client, graceScopes, ct: ct);
        }
        catch (SigningKeyUnavailableException ex)
        {
            throw await NoKeyForARetryAsync(
                ex, windowEnds, successorKey, spentToken, successor.ClientId, ct);
        }

        // The grace path mints against a successor that already exists, so the jti has to be appended
        // to it rather than passed in at creation. Without this write, an access token handed out on a
        // retry would survive revocation of the very refresh token it was issued against — and the
        // grace window is exactly where a stolen token racing the legitimate client gets served.
        var issued = new IssuedAccessToken { Jti = accessToken.Jti, ExpiresAt = accessToken.ExpiresAt };

        // Conditional on the successor still being live and as it was read, NOT an unconditional upsert.
        //
        // This was grantStore.StoreAsync — a full-row upsert on every provider. The instance written carries
        // ConsumedAt = null, and on DynamoDB and SQL the write also DROPS the top-level consumedAt guard
        // attribute that TryMarkConsumedAsync conditions on. So any consume or delete landing between the read
        // at the top of this method and this write was silently undone: a revoked refresh grant came back, and
        // rotation-replay detection stopped seeing the marker it depends on. The same
        // read-modify-blind-write shape already fixed for the device-poll timestamp, for
        // RecordSuccessfulLoginAsync, and for the profile-revert compensation.
        //
        // A successor consumed or revoked while this retry was being served means the retry must not be served:
        // the access token just minted would be untracked by any live grant and therefore unrevokable. Refusing
        // is also the right answer for the case this window exists to tolerate — a stolen token racing the
        // legitimate client. A write lost while the successor is still live is another matter, a concurrent
        // retry having recorded its own access token: null would send that to replay handling and end the
        // user's sessions, so it is made again on top of a fresh read.
        // A 503 tells the client to present the rotated token again after Retry-After, which once the window has
        // closed is read as replay and ends the user's sessions. So it is answered only while such a retry still
        // fits, and the attempts end early enough for one to. Where none fits there is nothing to end them early for:
        // this request came inside the window and may be the last that can, so it has the whole time.
        var writingSince = Clock.GetTimestamp();
        var untilNoRetryFits = windowEnds - Clock.GetUtcNow() - GrantBusyException.RetryAfter - RetryTravelTime;
        var budget = untilNoRetryFits > TimeSpan.Zero && untilNoRetryFits < GrantWriteBudget
            ? untilNoRetryFits
            : GrantWriteBudget;
        // Set once a write is made past that budget, which happens only where no other request can still be sent.
        var pastBudget = false;
        for (var losses = 1; ; losses++)
        {
            data.AccessTokens = PruneAccessTokens([.. data.AccessTokens ?? [], issued], DateTimeOffset.UtcNow);
            successor.Key = successorKey; // grants read back from storage carry no key; see the rotation note
            successor.Data = JsonSerializer.Serialize(data, ProtocolJsonContext.Default.RefreshTokenData);
            if (await grantStore.TryUpdateDataIfUnconsumedAsync(successor, ct))
                break;

            await DelayBeforeRewriteAsync(losses, ct);
            var current = await grantStore.GetAsync(successorKey, ct);
            if (current is null || current.ConsumedAt.HasValue)
            {
                // Met by a write made past the budget, a used successor is not read as replay: without that write
                // this retry was refused before the successor was used, and the chain the client went on with stood.
                if (pastBudget)
                {
                    logger.LogWarning(
                        "Grace-window retry for client {ClientId} met a used successor on a later write; answering "
                        + "invalid_grant. No access token was issued and nothing was revoked.", successor.ClientId);
                    throw new TokenRefusedException("The refresh token could not be used in time. Sign in again.");
                }

                logger.LogWarning(
                    "Grace-window retry for client {ClientId} lost the race to record its access token: the "
                    + "successor grant was consumed or revoked concurrently. Refusing the retry.",
                    successor.ClientId);
                return null;
            }

            // Asked again here, since a slow store can take a write well past its time, past the point where another
            // request still fits too. This one then has the whole of the write time, as one that came with no
            // retry left to it has: one slow lost write is not the end of it. After that, invalid_grant and not a
            // server error, which a client sends again: the token presented is spent, and nothing is revoked.
            var noRetryFits = windowEnds - Clock.GetUtcNow() <= GrantBusyException.RetryAfter + RetryTravelTime / 2;
            if (noRetryFits && Clock.GetElapsedTime(writingSince) >= GrantWriteBudget)
            {
                logger.LogWarning(
                    "Grace-window retry for client {ClientId} could not be written and the window ends too soon for "
                    + "another; answering invalid_grant. No access token was issued and nothing was revoked.",
                    successor.ClientId);
                throw new TokenRefusedException("The refresh token could not be used in time. Sign in again.");
            }

            if (!noRetryFits)
                ThrowIfGrantWriteTimeSpent(writingSince, successor.ClientId, budget);
            pastBudget |= noRetryFits && Clock.GetElapsedTime(writingSince) >= budget;

            successor = current;
            data = JsonSerializer.Deserialize(successor.Data, ProtocolJsonContext.Default.RefreshTokenData)
                ?? throw new TokenRefusedException("Failed to deserialize successor refresh token data");
        }

        logger.LogInformation(
            "Refresh token retry served from grace window. Client: {ClientId}, Subject: {SubjectId}",
            successor.ClientId, data.SubjectId);

        return new TokenResponse
        {
            AccessToken = accessToken.Token,
            // RFC 6749 §5.1: the lifetime of this token. Reporting the configured ceiling instead
            // overstated it whenever a federated session cap clamped the JWT's own exp.
            ExpiresIn = accessToken.ExpiresInSeconds,
            IdToken = idToken,
            RefreshToken = successorKey,
            Scope = string.Join(' ', graceScopes)
        };
    }

    public async Task<TokenResponse> HandleClientCredentialsAsync(
        string clientId,
        IEnumerable<string> scopes,
        IEnumerable<string>? resources = null,
        IReadOnlyDictionary<string, string>? extraParameters = null,
        CancellationToken ct = default)
    {
        var client = await clientStore.GetAsync(clientId, ct)
            ?? throw new TokenRefusedException($"Client '{clientId}' not found");

        if (!client.AllowedGrantTypes.Contains(GrantTypes.ClientCredentials))
            throw new TokenRefusedException($"Client '{clientId}' does not support client_credentials grant type");

        var scopeList = scopes.ToList();

        foreach (var scope in scopeList)
        {
            if (!client.AllowedScopes.Contains(scope))
                // Typed, so the OAuth error code does not depend on this sentence starting with "Scope '".
                // It did: TokenGrantHandlers maps the code by matching the message prefix, and only the
                // token-EXCHANGE handler carried that match — so an undeclared scope on client_credentials
                // answered invalid_grant where RFC 6749 §5.2 requires invalid_scope, telling a client its
                // grant was bad when the truth was that it had asked for a scope it does not hold. The
                // exchange path had the mapping and its sibling did not, which is how it went unnoticed.
                throw new ProtocolTokenException("invalid_scope",
                    $"Scope '{scope}' is not allowed for client '{clientId}'");
        }

        var resourceList = resources?.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        if (resourceList is { Count: > 0 })
        {
            // Same rule as the authorize path and the exchange path, from the one function all three read
            // — see ResourceAudiencePolicy for why an empty list is permissive only on a client that
            // predates AudiencesDeclared.
            foreach (var r in resourceList)
            {
                // Typed, not a bare InvalidOperationException. TokenGrantHandlers used to derive the error
                // CODE by string-matching the message prefix ("Resource '"), and ResourceAudiencePolicy's
                // message begins with a lowercase "resource '" — so moving this site onto the shared policy
                // had already silently downgraded RFC 8707's invalid_target to invalid_grant here, with no
                // test to notice. Routing a protocol error code through prose is the defect; this removes it.
                if (ResourceAudiencePolicy.RejectResource(client, r) is { } rejected)
                    throw new ProtocolTokenException("invalid_target", rejected);
            }
        }

        // Agent service mode: the ceiling applies alone (no user, so no floor), ask degrades
        // to deny (an approval has no one to ask), and the profile's lifetime cap clamps.
        var profile = agentProfileStore is null ? null : await agentProfileStore.GetAsync(clientId, ct);
        string? authorityJson = null;
        DateTimeOffset? notAfter = null;
        var expiresIn = client.AccessTokenLifetimeSeconds;
        if (profile is not null)
        {
            if (profile.Mode == AgentMode.Delegated)
                throw new ProtocolTokenException("unauthorized_client",
                    $"Client '{clientId}' is registered as a delegated-only agent; client_credentials is not permitted");

            var authority = await ApplyHighRiskDefaultsAsync(profile.Ceiling, profile.HighRiskDefault, ct);
            var unattended = MapAskPolicies(authority, ActionPolicy.Deny);

            // Ask degrades to deny here because an unattended grant has no one to ask — so a ceiling whose
            // actions are ALL ask (or whose high-risk default makes them so) permits nothing in this mode, and
            // every grant is dropped on serialization. That minted `authorization_details: []`, which the
            // resource side reads as UNRESTRICTED: the most tightly configured service agent got the
            // broadest token, from valid credentials and no attacker input at all. This path had no emptiness
            // guard of any kind.
            if (AuthorityJson.SerializesToNothing(unattended))
                throw new ProtocolTokenException("unauthorized_client",
                    $"Agent '{clientId}' has no authority available unattended: every action in its ceiling "
                    + "requires approval, and client_credentials has no user to ask");

            authorityJson = AuthorityJson.Serialize(unattended);
            notAfter = DateTimeOffset.UtcNow.AddSeconds(profile.MaxTokenLifetimeSeconds);
            expiresIn = Math.Min(expiresIn, profile.MaxTokenLifetimeSeconds);

            await RunAgentIssuanceGateAsync(
                new TokenIssuanceContext(clientId, null, GrantTypes.ClientCredentials, scopeList, authorityJson)
                {
                    EffectiveAuthorityJson = authorityJson,
                    // No organization, and there is none to give: client_credentials has no subject at
                    // all (note the null subjectId above). A host CAN bind a context to one of these
                    // tokens through IClientCredentialsClaimsTransformer, but that seam runs after this
                    // gate by design — see the comment below — so the gate cannot see its result, and
                    // pretending otherwise by reordering would let a transformer's output decide whether
                    // the gate that governs it runs. A host needing to veto on a machine token's bound
                    // context does it inside the transformer, which can refuse.
                }, ct);
        }

        // Host seam: a first-party service client may name the context its token acts in (an
        // organization_id, say) through non-protocol parameters, and the host decides whether that
        // binding stands and what claims it becomes. Runs after every protocol check above, so a
        // transformer only ever sees a client that is allowed the grant, the scopes and the resources.
        IReadOnlyDictionary<string, string>? forcedClaims = null;
        if (clientCredentialsTransformer is not null)
        {
            var transformed = await clientCredentialsTransformer.TransformAsync(
                client, scopeList, extraParameters ?? EmptyExtraParameters, ct);
            switch (transformed)
            {
                case ClientCredentialsClaimsResult.Rejected rejected:
                    throw new ProtocolTokenException(rejected.Error, rejected.Description);
                case ClientCredentialsClaimsResult.Allowed { Claims.Count: > 0 } allowed:
                    forcedClaims = allowed.Claims;
                    break;
            }
        }

        var minted = await MintAccessTokenAsync(
            null, client, scopeList, resourceList, authorityJson, null, notAfter, ct, forcedClaims);
        var accessToken = minted.Token;

        logger.LogInformation("Client credentials token issued for client {ClientId}", clientId);

        return new TokenResponse
        {
            AccessToken = accessToken,
            ExpiresIn = expiresIn,
            Scope = string.Join(' ', scopeList),
            AuthorizationDetails = ToElement(authorityJson),
        };
    }

    public async Task<TokenResponse> HandleTokenExchangeAsync(
        string clientId,
        string subjectToken,
        string subjectTokenType,
        string? requestedTokenType = null,
        IEnumerable<string>? scopes = null,
        IEnumerable<string>? resources = null,
        IEnumerable<string>? audiences = null,
        IReadOnlyDictionary<string, string>? extraParameters = null,
        string? actorToken = null,
        string? actorTokenType = null,
        string? authorizationDetailsJson = null,
        string? approvalId = null,
        CancellationToken ct = default)
    {
        if (subjectTokenType is not (TokenTypeIdentifiers.AccessToken or TokenTypeIdentifiers.Jwt))
            throw new TokenRefusedException(
                $"subject_token_type '{subjectTokenType}' is not supported (only this server's own access tokens can be exchanged)");

        if (requestedTokenType is not null and not (TokenTypeIdentifiers.AccessToken or TokenTypeIdentifiers.Jwt))
            throw new TokenRefusedException(
                $"requested_token_type '{requestedTokenType}' is not supported");

        var client = await clientStore.GetAsync(clientId, ct)
            ?? throw new TokenRefusedException($"Client '{clientId}' not found");

        if (!client.AllowedGrantTypes.Contains(GrantTypes.TokenExchange, StringComparer.OrdinalIgnoreCase))
            throw new TokenRefusedException($"Client '{clientId}' does not support token-exchange grant type");

        // Before the subject token is judged against the cached keys, of which there may be none, and before
        // any approval is consumed.
        SigningKeyUnavailableException.Require(keyManager);

        // Validate the subject token exactly like userinfo does: our issuer, our signing keys,
        // live lifetime — any audience, because the AS accepts its own tokens regardless of the
        // client they were minted for. The EXCHANGING client's authorization is what the grant
        // check above and the scope narrowing below enforce.
        var keys = keyManager.GetSecurityKeys().Select(ProtocolSigningKeyOps.JwkToSecurityKey).ToList();
        var validation = new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidateIssuer = true,
            ValidateAudience = true,
            AudienceValidator = (auds, _, _) => auds?.Any() == true,
            ValidateLifetime = true,
            IssuerSigningKeys = keys,
            ValidateIssuerSigningKey = true,
            // We signed this token ourselves, so accept only what we sign with.
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512],
            // Pin the token KIND, not just its signature. All four JWT mint sites in this server share one
            // issuer and one key, so "we signed it" says nothing about what it is. Without this an id_token
            // or a back-channel logout token passed every check here and was exchanged for a live access
            // token carrying the victim's sub and roles — and neither carries a jti, so the revocation
            // check below silently degraded to a no-op and RevocationEndpoint (which requires client_id and
            // jti) could not revoke them at all, leaving no operator remedy short of key rotation.
            ValidTypes = [TokenTypes.AccessTokenJwt],
            ClockSkew = TimeSpan.FromSeconds(60),
        };

        var handler = new JsonWebTokenHandler();
        var validated = await handler.ValidateTokenAsync(subjectToken, validation);
        if (!validated.IsValid)
            throw new TokenRefusedException("subject_token is not a valid access token issued by this server");

        var tokenClaims = validated.Claims;

        // Belt and braces for tokens minted BEFORE the typ header was stamped, which are still inside their
        // lifetime and would otherwise carry no typ and be rejected — or, on a handler that treats a missing
        // typ as acceptable, be let through. Only an access token has both of these: an id_token has
        // neither, and a logout token has neither. Requiring jti additionally guarantees the revocation
        // check above is meaningful rather than skipped.
        if (!tokenClaims.TryGetValue("client_id", out var clientIdProbe)
            || clientIdProbe is not string { Length: > 0 })
            throw new TokenRefusedException("subject_token carries no client_id and is not an access token");

        if (!tokenClaims.TryGetValue("jti", out var jtiProbe)
            || jtiProbe is not string { Length: > 0 })
            throw new TokenRefusedException("subject_token carries no jti and is not an access token");

        // An id_token carries nonce; a logout token carries events. Neither is ever an access token.
        if (tokenClaims.ContainsKey("events") || tokenClaims.ContainsKey("nonce"))
            throw new TokenRefusedException("subject_token is not an access token");

        // Revocation has to be honoured HERE, not only at the resource server. A revoked access token
        // keeps a valid signature and a live exp — that is the whole point of revoking before expiry —
        // so without this check the token can be handed to /connect/token and exchanged for a fresh,
        // unrevoked one. Revoking in response to a compromise would end the token's use at APIs while
        // leaving it able to mint successors.
        if (revokedTokenStore is not null
            && tokenClaims.TryGetValue("jti", out var subjectJti)
            && subjectJti is string subjectJtiValue
            && !string.IsNullOrEmpty(subjectJtiValue)
            && await revokedTokenStore.IsRevokedAsync(subjectJtiValue, ct))
        {
            throw new TokenRefusedException("subject_token has been revoked");
        }

        // Delegation of a user identity only: a client-credentials token has no sub to act for.
        if (!tokenClaims.TryGetValue("sub", out var subValue) || subValue is not string sub || string.IsNullOrEmpty(sub))
            throw new TokenRefusedException("subject_token carries no subject (sub) and cannot be exchanged");

        // An agent profile is what turns this exchange into a composite delegation; without
        // one the method behaves exactly as it always has (plus optional RAR narrowing below).
        var agentProfile = agentProfileStore is null ? null : await agentProfileStore.GetAsync(clientId, ct);

        // The profile makes this client's identity an ASSERTION — it becomes an entry in the `act` chain
        // and the subject of every approval recorded against the agent. Token exchange deliberately does
        // not require a confidential client in general (RFC 8693 imposes no such rule, and the BFF's
        // context-bound exchange is a public client doing exactly this), so the admin endpoint refuses to
        // attach a profile to a public client. That check does not survive the client: flip
        // RequireClientSecret off afterwards, delete the last secret, or seed the client public, and the
        // profile stays attached to a client_id anyone who knows it can present. Re-checking at mint binds
        // the invariant to the moment the assertion is made, so no write path can leave it broken.
        if (agentProfile is not null && !client.IsConfidential)
            throw new ProtocolTokenException("invalid_client",
                $"Client '{clientId}' carries an agent profile but is not a confidential client; the " +
                "agent identity asserted in the act chain must be authenticated");

        if (actorToken is not null)
        {
            if (agentProfile is null)
                throw new ProtocolTokenException("invalid_request", "actor_token is not supported for this client");
            if (actorTokenType is not (TokenTypeIdentifiers.AccessToken or TokenTypeIdentifiers.Jwt))
                throw new ProtocolTokenException("invalid_request",
                    $"actor_token_type '{actorTokenType}' is not supported");

            // D2: the actor IS the authenticated client. An actor token may corroborate that
            // identity (RFC 8693 conformance) but can never substitute a different one.
            var actorValidated = await handler.ValidateTokenAsync(actorToken, validation);
            if (!actorValidated.IsValid)
                throw new ProtocolTokenException("invalid_grant",
                    "actor_token is not a valid access token issued by this server");
            if (!actorValidated.Claims.TryGetValue("client_id", out var actorClientValue) ||
                actorClientValue is not string actorClientId ||
                !string.Equals(actorClientId, clientId, StringComparison.Ordinal))
                throw new ProtocolTokenException("invalid_grant",
                    "actor_token was issued to a different client than the one authenticating");
        }

        var subjectScopes = tokenClaims.TryGetValue("scope", out var scopeValue) && scopeValue is string scopeStr
            ? scopeStr.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
            : [];

        // Downscoping only, never escalation: explicit requests must sit inside BOTH the subject
        // token's scopes and the exchanging client's allowed scopes. No request → the intersection,
        // minus offline_access (an exchange never issues a refresh token).
        var requestedScopes = scopes?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        List<string> grantedScopes;
        if (requestedScopes is { Count: > 0 })
        {
            foreach (var s in requestedScopes)
            {
                if (!subjectScopes.Contains(s))
                    throw new ProtocolTokenException("invalid_scope",
                        $"Scope '{s}' exceeds the subject token's scopes");
                if (!client.AllowedScopes.Contains(s))
                    throw new ProtocolTokenException("invalid_scope",
                        $"Scope '{s}' is not allowed for client '{clientId}'");
            }
            grantedScopes = requestedScopes;
        }
        else
        {
            grantedScopes = subjectScopes
                .Where(s => client.AllowedScopes.Contains(s) && s != StandardScopes.OfflineAccess)
                .ToList();
        }

        // RFC 8707 resource + RFC 8693 audience both narrow aud; both must be pre-registered on
        // the exchanging client. resource values must additionally be absolute URIs.
        // On the EXCHANGE path an empty Audiences list denies rather than meaning "unset".
        //
        // The "empty means unset, not deny-all" convention is deliberate at authorize and
        // client_credentials, where it exists so a dynamically-registered client — which RFC 7591
        // gives no way to declare audiences — can still name a resource. But the consequence differs
        // in kind here: a client with no registered audiences could aim the exchanged token at ANY
        // audience it named, and the subject token's own `aud` is never consulted (the subject-token
        // validator accepts any non-empty audience), so the value landed verbatim in the minted
        // token's `aud`. A client permitted to exchange tokens must declare the targets it may aim
        // them at.
        // Through ResourceAudiencePolicy, like the authorize and client_credentials paths.
        //
        // This kept its own copy of the rule, and the copy was the defective version: `Uri.TryCreate(r,
        // UriKind.Absolute, …)` SUCCEEDS on a bare path on Unix, because the runtime infers a `file:`
        // scheme — so `resource=/admin` passed the shape check, and a client whose stored Audiences held a
        // bare path (a row written before the policy existed, or one a config seeder wrote without going
        // through it) then passed the membership check too and received a tenant-signed token whose `aud`
        // was `/admin`. The policy's IsAbsoluteUriWithWrittenScheme is what refuses that.
        //
        // The RFC 8693 `audience` values got no shape check at all here, only membership. Same rule now
        // applies to both lists: naming a target is a client's declaration either way.
        var targetAudiences = new List<string>();
        foreach (var value in (resources ?? []).Concat(audiences ?? [])
                     .Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            if (Authagonal.Core.Services.ResourceAudiencePolicy.RejectResource(client, value) is { } why)
                throw new ProtocolTokenException("invalid_target", why);
            targetAudiences.Add(value);
        }

        // Rebuild the subject from the validated token rather than the user store: the exchange
        // is a projection of an existing session, not a fresh sign-in. roles/groups map back to
        // their first-class slots; every other non-protocol claim goes through CustomAttributes so
        // the NEW scope set's UserClaims gating decides what the downscoped token re-releases.
        var customAttributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in tokenClaims)
        {
            if (ReservedClaimNames.Contains(key)) continue;
            var stringValue = value switch
            {
                string s => s,
                bool b => b ? "true" : "false",
                int or long or double or decimal => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
                _ => null, // arrays/objects other than roles/groups don't round-trip
            };
            if (stringValue is not null)
                customAttributes[key] = stringValue;
        }

        // The exchanging client's own organization restriction, applied to the organization the subject
        // token carries. Copying org_id across without this check was a hole in exactly the direction
        // the restriction exists to close: a client registered to serve customer A could be handed any
        // user's token for customer B and exchange it into a token that still says B, with the
        // restriction never consulted because no `organization` parameter was involved. RestrictedTo is
        // a statement about which customers a client may act for, and an exchange is it acting.
        // `?? []` because the model's initializer does not survive JSON binding: a request body with an
        // explicit `"restrictedToOrganizationIds": null` leaves the property null, and reading .Count on
        // it here would turn a malformed admin payload into a NullReferenceException on every later
        // exchange. The admin endpoints normalise it too; this is the guard at the point of use.
        var restricted = client.RestrictedToOrganizationIds ?? [];
        var subjectOrganizationId = ExtractString(tokenClaims, "org_id");
        var subjectRoles = ExtractStringList(tokenClaims, "roles");
        var subjectGroups = ExtractStringList(tokenClaims, "groups");

        // The subject token's own client_id — the application the user authorized, as opposed to the
        // client performing this exchange. It is stripped from CustomAttributes as a reserved claim,
        // so the transformer has no other way to reach it.
        var subjectClientId = tokenClaims.TryGetValue("client_id", out var subjectClientValue)
            ? subjectClientValue as string
            : null;

        // What the subject token says about its organization was true when it was issued. A membership ends
        // without the token ending, so whoever resolves refreshes is asked what one would say now, and the
        // exchange only ever narrows to that: the organization, the roles, the groups and the role-gated scopes.
        var standing = subjectOrganizationId is null
            ? null
            : await subjectResolver.ResolveExchangeStandingAsync(sub, subjectOrganizationId,
                new OidcSubjectResolutionContext(subjectClientId ?? clientId, grantedScopes, targetAudiences), ct);
        if (standing is not null)
        {
            if (!standing.OrganizationStands)
                subjectOrganizationId = null;
            subjectRoles = StillHeld(subjectRoles, standing.Roles);
            subjectGroups = StillHeld(subjectGroups, standing.Groups);

            var open = await _scopeRoleGate.FilterAsync(grantedScopes, standing.Roles, ct);
            if (open.Count < grantedScopes.Count)
            {
                if (requestedScopes is { Count: > 0 } || open.Count == 0)
                    throw new ProtocolTokenException("invalid_scope",
                        $"Scope '{grantedScopes.Except(open, StringComparer.Ordinal).First()}' is no longer open to the subject");
                grantedScopes = [.. open];
            }
        }

        if (restricted.Count > 0 &&
            (subjectOrganizationId is null ||
             !restricted.Contains(subjectOrganizationId, StringComparer.Ordinal)))
        {
            // invalid_target, matching every other "this client may not aim a token there" refusal on
            // this path (see the resource/audience policy above).
            throw new ProtocolTokenException("invalid_target",
                $"Client '{clientId}' is not permitted for the organization named by the subject token.");
        }

        var subjectExpiry = tokenClaims.TryGetValue("exp", out var expValue)
            ? DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(expValue, System.Globalization.CultureInfo.InvariantCulture))
            : DateTimeOffset.UtcNow;

        var subject = new OidcSubject
        {
            SubjectId = sub,
            Roles = subjectRoles,
            Groups = subjectGroups,
            CustomAttributes = customAttributes.Count > 0 ? customAttributes : null,
            // The organization travels with the exchange, like roles and groups and for a stronger
            // reason than either. Every reserved name is skipped when CustomAttributes is rebuilt
            // above, and org_id/org_slug/org_name are reserved — so the exchanged token came out
            // naming NO organization at all, while its subject token named one. An exchange is a
            // projection of an existing session (see the comment on the rebuild), and a projection
            // that drops the customer it was acting for is not narrower, it is unattributed: a
            // resource server gating on org_id would have read the downscoped token as belonging
            // nowhere and, depending on which way it fails, either refused it or treated it as
            // unscoped. The transformer below may still overwrite these deliberately — a
            // context-bound exchange re-binding to another organization is its whole purpose — but it
            // has to say so rather than inherit silence.
            OrganizationId = subjectOrganizationId,
            OrganizationSlug = subjectOrganizationId is null ? null : ExtractString(tokenClaims, "org_slug"),
            OrganizationName = subjectOrganizationId is null ? null : ExtractString(tokenClaims, "org_name"),
            // Not carried: OrganizationExplicitlySelected. It governs the refresh carry-forward, and
            // an exchanged token has no refresh chain of its own — it is capped at the subject
            // token's exp and dies with it.
            //
            // The exchanged token may never outlive the token it was derived from — that cap is
            // what makes "short-lived downscoped token" true by construction, and it composes
            // with any upstream session cap already clamped into the subject token's exp.
            SessionMaxExpiresAt = subjectExpiry,
        };

        // Host seam for context-bound exchanges (e.g. project/workspace tokens): the transformer
        // validates any extra request parameters against the host's own authority and forces the
        // resulting binding claims onto the subject. Rejection surfaces as invalid_target.
        var handed = subject;
        var transformed = await exchangeTransformer.TransformAsync(
            subject, client, grantedScopes, extraParameters ?? EmptyExtraParameters,
            new TokenExchangeContext(subjectClientId), ct);
        switch (transformed)
        {
            case OidcSubjectResult.Rejected rejected:
                throw new TokenRefusedException(
                    $"Exchange rejected: {rejected.Description ?? rejected.Reason.ToString()}");
            case OidcSubjectResult.Allowed allowed:
                subject = allowed.Subject;
                break;
        }

        // An organization the transformer put there is the host's binding, which the person's standing does not decide.
        var organizationBoundByHost = subject.OrganizationId is { Length: > 0 } bound
            && !string.Equals(bound, handed.OrganizationId, StringComparison.Ordinal);

        // A slug and a name it was handed and left are those of the organization it bound away from.
        if (organizationBoundByHost)
        {
            subject = subject with
            {
                OrganizationSlug = string.Equals(subject.OrganizationSlug, handed.OrganizationSlug, StringComparison.Ordinal)
                    ? null
                    : subject.OrganizationSlug,
                OrganizationName = string.Equals(subject.OrganizationName, handed.OrganizationName, StringComparison.Ordinal)
                    ? null
                    : subject.OrganizationName,
            };
        }

        // The transformer may shorten the lifetime but never lengthen it past the subject token.
        var effectiveExpiry = subject.SessionMaxExpiresAt is { } transformedCap && transformedCap < subjectExpiry
            ? transformedCap
            : subjectExpiry;

        // ── Fine-grained authority ────────────────────────────────────────────────────────
        // Two operands are always available: the subject token's own authorization_details
        // claim (absent = unrestricted, garbled = empty — a narrow token must never widen)
        // and the request's authorization_details parameter.
        var requestedAuthority = AuthoritySet.Unrestricted;
        if (authorizationDetailsJson is not null &&
            !AuthorityJson.TryParse(authorizationDetailsJson, out requestedAuthority))
            throw new ProtocolTokenException("invalid_authorization_details",
                "authorization_details must be an RFC 9396 array of objects with a string 'type'");

        // RFC 9396 §5: the AS must reject a `type` it does not understand. Unknown types were parsed,
        // carried through the intersection and RE-EMITTED into the signed claim, so the token asserted
        // authority over a resource this AS has no definition for — a resource server that trusts the
        // issuer would honour a grant nobody here could evaluate or audit. Only enforced when a catalog is
        // registered; a host with no catalog has no vocabulary to check against.
        if (connectorCatalog is not null && !requestedAuthority.IsUnrestricted)
        {
            foreach (var grant in requestedAuthority.Grants)
            {
                var descriptor = await connectorCatalog.GetAsync(grant.Type, ct);
                if (descriptor is null)
                    throw new ProtocolTokenException("invalid_authorization_details",
                        $"unknown authorization_details type '{grant.Type}'");

                if (descriptor.Actions is { Count: > 0 })
                {
                    var unknown = grant.Actions.FirstOrDefault(a =>
                        !descriptor.Actions.Any(d => string.Equals(d.Name, a, StringComparison.Ordinal)));
                    if (unknown is not null)
                        throw new ProtocolTokenException("invalid_authorization_details",
                            $"unknown action '{unknown}' for authorization_details type '{grant.Type}'");
                }
            }
        }

        var subjectAuthority = ReadAuthorityClaim(subjectToken);

        AuthoritySet? effective = null;
        string? actorJson = null;
        string? consumedApprovalId = null;
        IReadOnlyList<string> priorChain = [];

        if (agentProfile is not null)
        {
            if (agentProfile.Mode == AgentMode.Service)
                throw new ProtocolTokenException("unauthorized_client",
                    $"Client '{clientId}' is registered as a service-mode agent; token exchange is not permitted");

            // The floor: no standing consent, no delegation — the ceiling alone grants nothing.
            var consentGrant = await grantStore.GetAsync(AgentConsent.Key(sub, clientId), ct);
            AuthoritySet floor = AuthoritySet.Empty;
            // SubjectId and ClientId are re-checked on the retrieved record, not inferred from the key
            // that found it. Trusting the key alone makes consent only as strong as key construction:
            // any future change to the format, or a subject id containing the separator, could make one
            // user's standing consent answer for another's — and standing agent consent is what lets an
            // agent mint delegated tokens without further interaction. The approval path already
            // re-checks both; this one did not.
            var hasConsent = consentGrant is not null
                && consentGrant.Type == AgentConsent.GrantType
                && consentGrant.ExpiresAt > DateTimeOffset.UtcNow
                && string.Equals(consentGrant.SubjectId, sub, StringComparison.Ordinal)
                && string.Equals(consentGrant.ClientId, clientId, StringComparison.Ordinal)
                && AgentConsent.TryParse(consentGrant.Data, out floor, out _);
            if (!hasConsent)
                throw new ProtocolTokenException("invalid_grant",
                    "consent_required: the subject has not granted this agent standing consent");

            // Sub-delegation depth: every actor already in the chain must have budget for one
            // more hop beneath it. An actor without a registered profile has budget 0.
            priorChain = ReadActorChain(subjectToken);
            for (var i = 0; i < priorChain.Count; i++)
            {
                var actorProfile = await agentProfileStore!.GetAsync(priorChain[i], ct);
                var budget = actorProfile?.MaxDelegationDepth ?? 0;
                if (i + 1 > budget)
                    throw new ProtocolTokenException("invalid_grant",
                        $"delegation depth exceeded: agent '{priorChain[i]}' permits {budget} hop(s) of sub-delegation");
            }

            // The invariant, literally: ceiling ∩ consent ∩ request ∩ what the subject token
            // itself already carried (which is what makes each further hop attenuate).
            var granted = agentProfile.Ceiling.Intersect(floor);

            // RFC 9396 §5, the member half. The type/action half above is only checked when a connector
            // catalog is registered; there is no schema for MEMBERS at all, so anything the parser did
            // not recognise became a "constraint" — and a constraint on one side of a meet carries over.
            // Refused here, against what the ceiling and consent actually granted, so an invented member
            // cannot ride the intersection into the signed claim.
            if (granted.FindUngrantedConstraint(requestedAuthority) is { } ungranted)
                throw new ProtocolTokenException("invalid_authorization_details",
                    $"'{ungranted.Member}' is not a member of the granted authority for type " +
                    $"'{ungranted.Type}'; only members the ceiling and consent define may be requested");

            effective = granted
                // The request and the subject token are supplied by the requesting party, so neither DECIDES
                // action policy — either may raise one (narrowing), but neither may create the explicit entry
                // that suppresses the profile's high-risk default. Without this an agent suppressed its own
                // approval gate with "action_policies": {"transfer": "auto"} in its own request. See
                // AuthoritySet.Intersect.
                .Intersect(requestedAuthority, merger: null, otherDecidesPolicy: false)
                .Intersect(subjectAuthority, merger: null, otherDecidesPolicy: false);
            effective = await ApplyHighRiskDefaultsAsync(effective, agentProfile.HighRiskDefault, ct);

            // Explicitly requested authority that the intersection denied is a hard error, not
            // a silent narrowing — an agent must not believe it holds authority it lacks.
            if (!requestedAuthority.IsUnrestricted)
            {
                var denied = requestedAuthority.Grants
                    .SelectMany(g => g.Actions.Select(a => (g.Type, Action: a)))
                    .Where(p => effective.PolicyFor(p.Type, p.Action) == ActionPolicy.Deny)
                    .Select(p => $"{p.Type}:{p.Action}")
                    .ToList();
                // RFC 9396 §5 defines invalid_authorization_details for authorization_details the AS
                // will not grant. invalid_target is RFC 8707's code for an unacceptable `resource` —
                // a different parameter — so a client that handled the two separately (retry with a
                // narrower resource vs. re-request the authority) was told to do the wrong thing.
                if (denied.Count > 0)
                    throw new ProtocolTokenException("invalid_authorization_details",
                        $"requested authority is not grantable: {string.Join(", ", denied)}");
            }

            if (effective.Grants.Count == 0)
                throw new ProtocolTokenException("invalid_authorization_details",
                    "the intersection of ceiling, consent and request grants no authority");

            // Ask-gate: any ask-policy action in the slice parks the exchange on a pending
            // approval; approval_id resumes it. The hash binds the approval to this exact
            // request shape — and to the CURRENT policy state, so an admin edit between park
            // and poll invalidates the approval instead of minting stale authority.
            var askActions = effective.Grants
                .SelectMany(g => g.Actions
                    .Where(a => g.PolicyFor(a) == ActionPolicy.Ask)
                    .Select(a => $"{g.Type}:{a}"))
                .ToList();
            if (askActions.Count > 0)
            {
                var requestHash = ComputeRequestHash(
                    clientId, sub, grantedScopes, targetAudiences, AuthorityJson.Serialize(effective),
                    extraParameters);
                if (approvalId is not null)
                {
                    var approvedSlice = await RedeemApprovalAsync(approvalId, clientId, sub, requestHash, ct);
                    // Re-guard against the live ceiling/floor, then mark the asked-and-answered
                    // actions auto so the resource side doesn't gate them a second time.
                    effective = MapAskPolicies(
                        approvedSlice.Intersect(agentProfile.Ceiling).Intersect(floor),
                        ActionPolicy.Auto);
                    consumedApprovalId = approvalId;
                }
                else
                {
                    var id = await CreatePendingApprovalAsync(
                        clientId, sub, effective, askActions, requestHash,
                        extraParameters ?? EmptyExtraParameters, ct);
                    throw new ApprovalPendingException(id, Approval.PollIntervalSeconds);
                }
            }

            // Composite identity, never impersonation: sub stays the user; this agent goes on
            // top of the act chain, prior actors nest inside (RFC 8693 §4.1).
            actorJson = BuildActorClaim(clientId, subjectToken);

            // Profile lifetime cap composes with the subject-token remainder and session caps.
            var profileCap = DateTimeOffset.UtcNow.AddSeconds(agentProfile.MaxTokenLifetimeSeconds);
            if (profileCap < effectiveExpiry)
                effectiveExpiry = profileCap;
        }
        else if (!requestedAuthority.IsUnrestricted || !subjectAuthority.IsUnrestricted)
        {
            // No profile — plain exchange. Authority may only NARROW here, never originate.
            //
            // The subject token has authority to attenuate only if it carries an authorization_details
            // claim. When it does not, ReadAuthorityClaim yields Unrestricted, and
            // Unrestricted.Intersect(requested) returns `requested` VERBATIM (AuthoritySet.cs:62-63) — so
            // the client's request became the claim the AS signed. That is authority forgery, not
            // narrowing: any client holding the exchange grant could mint an issuer-signed token asserting
            // fine-grained authority (payment initiation, and so on) that no admin ceiling, no consent
            // record and no user interaction ever produced. And it is the universal case, because no token
            // issued via the authorization-code, refresh, device or profile-less client-credentials paths
            // carries authorization_details at all.
            //
            // A client with nothing to attenuate has nothing to request.
            if (subjectAuthority.IsUnrestricted && !requestedAuthority.IsUnrestricted)
                throw new ProtocolTokenException("invalid_authorization_details",
                    "the subject token carries no authorization_details to narrow, so this exchange cannot " +
                    "request any; an agent profile is required to originate authority");

            // Same member check as the profile branch: the subject token's own claim is the vocabulary
            // an attenuating request may narrow within, and a member it never carried was granted by
            // nobody — see AuthoritySet.FindUngrantedConstraint.
            if (subjectAuthority.FindUngrantedConstraint(requestedAuthority) is { } ungrantedMember)
                throw new ProtocolTokenException("invalid_authorization_details",
                    $"'{ungrantedMember.Member}' is not a member of the subject token's authority for type " +
                    $"'{ungrantedMember.Type}'; an exchange may narrow the authority it holds, not add to it");

            // Same provenance rule as the profile branch: the request is the requesting party's.
            effective = subjectAuthority.Intersect(requestedAuthority, merger: null, otherDecidesPolicy: false);
            if (effective.Grants.Count == 0)
                throw new ProtocolTokenException("invalid_authorization_details",
                    "the requested authorization_details are not within the subject token's authority");
        }

        // Delegation provenance survives an exchange by a client that has NO agent profile. Both the act
        // chain and the sub-delegation budget used to be handled only inside the profile branch above, so an
        // unprofiled exchange client stripped the RFC 8693 `act` chain and skipped MaxDelegationDepth
        // entirely — laundering a delegated token into one that looks first-party, with no record of the
        // agents it passed through and no bound on how many more hops it could take.
        if (agentProfile is null && actorJson is null && !string.IsNullOrEmpty(subjectToken))
        {
            var carriedChain = ReadActorChain(subjectToken);
            if (carriedChain.Count > 0)
            {
                if (agentProfileStore is not null)
                {
                    for (var i = 0; i < carriedChain.Count; i++)
                    {
                        var actorProfile = await agentProfileStore.GetAsync(carriedChain[i], ct);
                        var budget = actorProfile?.MaxDelegationDepth ?? 0;
                        if (i + 1 > budget)
                            throw new ProtocolTokenException("invalid_grant",
                                $"delegation depth exceeded: agent '{carriedChain[i]}' permits {budget} hop(s) of sub-delegation");
                    }
                }

                // This client IS acting on the subject's behalf, profile or not — record it on top of the
                // existing chain rather than discarding the chain.
                actorJson = BuildActorClaim(clientId, subjectToken);
            }
        }

        subject = subject with { SessionMaxExpiresAt = effectiveExpiry };

        // Asked of the WIRE form, not the structural set. The Grants.Count checks above cannot see this: a
        // grant whose constraint met to nothing is still IN the set and PolicyFor reports its actions
        // grantable, but ToNode drops it — and `authorization_details: []` evaluates as UNRESTRICTED at the
        // resource server. See AuthorityJson.SerializesToNothing.
        if (effective is not null && AuthorityJson.SerializesToNothing(effective))
            throw new ProtocolTokenException("invalid_authorization_details",
                "the granted authority permits nothing once denied actions and unsatisfiable constraints are "
                + "removed; no token can express it");

        var effectiveJson = effective is null ? null : AuthorityJson.Serialize(effective);

        if (agentProfile is not null)
        {
            // Called here, AFTER `effective` is computed and before the token is created, so the gate
            // sees what is actually being granted rather than what was asked for.
            await RunAgentIssuanceGateAsync(new TokenIssuanceContext(
                clientId, sub, GrantTypes.TokenExchange, grantedScopes, authorizationDetailsJson)
            {
                EffectiveAuthorityJson = effectiveJson,
                // The delegated mint is the one a gate most needs the organization for: it is minting
                // USER authority for an agent, and "which customer" is half of that decision.
                OrganizationId = subject.OrganizationId,
                OrganizationSlug = subject.OrganizationSlug,
            }, ct);
        }

        var accessToken = (await MintAccessTokenAsync(
            subject, client, grantedScopes, targetAudiences.Count > 0 ? targetAudiences : null,
            effectiveJson, actorJson, null, ct, organizationBoundByHost: organizationBoundByHost)).Token;

        var expiresIn = (int)Math.Max(0, Math.Min(
            client.AccessTokenLifetimeSeconds,
            (effectiveExpiry - DateTimeOffset.UtcNow).TotalSeconds));

        if (agentProfile is not null)
        {
            await Hooks.RunOnDelegationMintedAsync(new DelegationAudit(
                sub, [clientId, .. priorChain], effectiveJson!, effectiveExpiry, consumedApprovalId), ct);
            logger.LogInformation(
                "Delegation minted. Agent: {ClientId}, Subject: {SubjectId}, Chain depth: {Depth}, Approval: {ApprovalId}",
                clientId, sub, priorChain.Count + 1, consumedApprovalId ?? "none");
        }
        else
        {
            logger.LogInformation(
                "Token exchange issued downscoped token. Client: {ClientId}, Subject: {SubjectId}, Scopes: {Scopes}",
                clientId, sub, string.Join(' ', grantedScopes));
        }

        return new TokenResponse
        {
            AccessToken = accessToken,
            IssuedTokenType = TokenTypeIdentifiers.AccessToken,
            ExpiresIn = expiresIn,
            Scope = string.Join(' ', grantedScopes),
            AuthorizationDetails = ToElement(effectiveJson),
        };
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyExtraParameters =
        new Dictionary<string, string>(StringComparer.Ordinal);

    // ── Agentic delegation helpers ───────────────────────────────────────────────────────

    /// <summary>The subject token's authorization_details claim: absent = unrestricted,
    /// garbled = empty — a corrupt narrow token must never evaluate wider than minted.</summary>
    private static AuthoritySet ReadAuthorityClaim(string token)
    {
        var jwt = new JsonWebToken(token);
        if (!jwt.TryGetPayloadValue<JsonElement>(AuthorityClaims.AuthorizationDetails, out var element))
            return AuthoritySet.Unrestricted;
        return AuthorityJson.TryParse(element.GetRawText(), out var set) ? set : AuthoritySet.Empty;
    }

    /// <summary>Walks the RFC 8693 act chain of a token: outermost (most recent actor) first.</summary>
    private static IReadOnlyList<string> ReadActorChain(string token)
    {
        var jwt = new JsonWebToken(token);
        if (!jwt.TryGetPayloadValue<JsonElement>(AuthorityClaims.Actor, out var act))
            return [];

        var chain = new List<string>();
        while (act.ValueKind == JsonValueKind.Object)
        {
            if (!act.TryGetProperty("sub", out var actorSub) || actorSub.ValueKind != JsonValueKind.String)
                break;
            chain.Add(actorSub.GetString()!);
            if (!act.TryGetProperty(AuthorityClaims.Actor, out var nested))
                break;
            act = nested;
        }
        return chain;
    }

    /// <summary>New act claim: this actor on top, the subject token's chain nested inside.</summary>
    private static string BuildActorClaim(string actorClientId, string subjectToken)
    {
        var node = new JsonObject { ["sub"] = actorClientId };
        var jwt = new JsonWebToken(subjectToken);
        if (jwt.TryGetPayloadValue<JsonElement>(AuthorityClaims.Actor, out var prior) &&
            prior.ValueKind == JsonValueKind.Object)
        {
            node[AuthorityClaims.Actor] = JsonNode.Parse(prior.GetRawText());
        }
        return node.ToJsonString();
    }

    /// <summary>
    /// Applies the profile's high-risk default to catalog-flagged actions that neither the
    /// ceiling nor the consent pinned explicitly (an explicit per-action entry — even auto —
    /// is a deliberate admin/user decision and wins).
    /// </summary>
    private async Task<AuthoritySet> ApplyHighRiskDefaultsAsync(
        AuthoritySet set, ActionPolicy highRiskDefault, CancellationToken ct)
    {
        if (highRiskDefault == ActionPolicy.Auto || connectorCatalog is null || set.IsUnrestricted)
            return set;

        List<AuthorityGrant>? rebuilt = null;
        foreach (var grant in set.Grants)
        {
            var descriptor = await connectorCatalog.GetAsync(grant.Type, ct);
            if (descriptor?.Actions is null) continue;

            Dictionary<string, ActionPolicy>? policies = null;
            foreach (var action in grant.Actions)
            {
                if (grant.ActionPolicies.ContainsKey(action)) continue;
                if (!descriptor.Actions.Any(a =>
                        a.HighRisk && string.Equals(a.Name, action, StringComparison.Ordinal)))
                    continue;
                policies ??= new Dictionary<string, ActionPolicy>(grant.ActionPolicies, StringComparer.Ordinal);
                policies[action] = highRiskDefault;
            }
            if (policies is null) continue;

            rebuilt ??= [.. set.Grants];
            rebuilt[rebuilt.IndexOf(grant)] = grant with { ActionPolicies = policies };
        }
        return rebuilt is null ? set : AuthoritySet.From(rebuilt);
    }

    /// <summary>Rewrites every ask policy to <paramref name="askBecomes"/>: deny for service
    /// mints (no user to ask), auto after a consumed approval (asked and answered).</summary>
    private static AuthoritySet MapAskPolicies(AuthoritySet set, ActionPolicy askBecomes)
    {
        if (set.IsUnrestricted) return set;
        var rebuilt = set.Grants.Select(grant =>
        {
            if (!grant.ActionPolicies.Values.Contains(ActionPolicy.Ask)) return grant;
            var policies = grant.ActionPolicies.ToDictionary(
                p => p.Key,
                p => p.Value == ActionPolicy.Ask ? askBecomes : p.Value,
                StringComparer.Ordinal);
            return grant with { ActionPolicies = policies };
        }).ToList();
        return AuthoritySet.From(rebuilt);
    }

    /// <summary>Binds an approval to the exact request shape (and current policy state) it was
    /// minted for — a retry with different scopes, audiences or authority cannot spend it.</summary>
    /// <param name="extraParameters">
    /// The host extension parameters — every non-protocol form field, which the exchange forwards to
    /// <c>ITokenExchangeSubjectTransformer</c>.
    /// </param>
    /// <remarks>
    /// These were omitted from the hash, and they are exactly the dimension a context-bound exchange
    /// is scoped by: the transformer is the documented seam for project/workspace tokens, and it
    /// "forces the resulting binding claims onto the subject". Because it runs before the authority
    /// section and nothing covered its inputs, the request parked for approval and the request that
    /// redeemed it could differ in precisely the parameter that decides WHICH tenant the approved
    /// authority binds to — while the documentation claimed approvals are "bound to the exact request
    /// shape". The approval UI shows the client, the pending type:action pairs and the authority
    /// slice, never the context binding, so a human could not compensate for the gap either.
    /// <para>
    /// Every component is length-prefixed rather than newline-joined. The previous encoding was
    /// ambiguous on its own terms — a clientId or subjectId containing a newline could impersonate a
    /// field boundary — and adding free-form host parameters to a delimiter-joined string would have
    /// made that reachable rather than theoretical.
    /// </para>
    /// </remarks>
    private static string ComputeRequestHash(
        string clientId, string subjectId, IEnumerable<string> scopes,
        IEnumerable<string> audiences, string effectiveAuthorityJson,
        IReadOnlyDictionary<string, string>? extraParameters = null)
    {
        var builder = new StringBuilder();

        void Append(string value)
        {
            builder.Append(value.Length).Append(':').Append(value).Append('|');
        }

        Append(clientId);
        Append(subjectId);
        Append(string.Join(' ', scopes.Order(StringComparer.Ordinal)));
        Append(string.Join(' ', audiences.Order(StringComparer.Ordinal)));
        Append(effectiveAuthorityJson);

        foreach (var (name, value) in (extraParameters ?? EmptyExtraParameters).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Append(name);
            Append(value);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>
    /// How many distinct approvals one agent may leave awaiting a single user's decision. A human queue is
    /// a scarce resource; without a cap an agent could bury a genuine request under noise.
    /// </summary>
    private const int MaxOutstandingApprovalsPerAgent = 20;

    private async Task<string> CreatePendingApprovalAsync(
        string clientId, string subjectId, AuthoritySet slice,
        IReadOnlyList<string> pendingActions, string requestHash,
        IReadOnlyDictionary<string, string> context, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;

        // Idempotency + a flood bound. Nothing previously stopped an agent with standing consent from
        // parking an unbounded number of approvals in a human's queue: every retry of the SAME request
        // created another one, and a loop could bury a genuine request under noise (or exhaust grant
        // storage). RequestHash already identifies the exact request, so an identical pending approval is
        // returned rather than duplicated, and distinct ones are capped per (agent, subject).
        var existing = await grantStore.GetBySubjectAsync(subjectId, ct);
        var pending = existing
            .Where(g => g.Type == Approval.GrantType
                        && string.Equals(g.ClientId, clientId, StringComparison.Ordinal)
                        && g.ExpiresAt > now)
            .ToList();

        foreach (var g in pending)
        {
            var parsed = Approval.Parse(g.Data);
            if (parsed is { Status: ApprovalStatus.Pending }
                && string.Equals(parsed.RequestHash, requestHash, StringComparison.Ordinal))
            {
                logger.LogInformation(
                    "Reusing pending approval {ApprovalId} for an identical request from agent {ClientId}",
                    parsed.Id, clientId);
                return parsed.Id;
            }
        }

        if (pending.Count >= MaxOutstandingApprovalsPerAgent)
            throw new ProtocolTokenException("invalid_grant",
                $"too many approvals are already awaiting this user's decision for this agent " +
                $"(limit {MaxOutstandingApprovalsPerAgent}); resolve or let them expire before requesting more");

        var id = Guid.NewGuid().ToString("N");
        var data = new ApprovalData
        {
            Id = id,
            ClientId = clientId,
            SubjectId = subjectId,
            Slice = slice,
            PendingActions = pendingActions,
            RequestHash = requestHash,
            Context = context,
            Status = ApprovalStatus.Pending,
            CreatedAt = now,
        };
        await grantStore.StoreAsync(new PersistedGrant
        {
            Key = Approval.Key(id),
            Type = Approval.GrantType,
            SubjectId = subjectId,
            ClientId = clientId,
            Data = Approval.Serialize(data),
            CreatedAt = now,
            ExpiresAt = now.AddSeconds(protocolOptions.Value.ApprovalLifetimeSeconds),
        }, ct);

        await Hooks.RunOnApprovalRequestedAsync(
            new ApprovalAudit(id, clientId, subjectId, pendingActions, "pending"), ct);

        logger.LogInformation(
            "Delegation parked on approval {ApprovalId}. Agent: {ClientId}, Subject: {SubjectId}, Actions: {Actions}",
            id, clientId, subjectId, string.Join(", ", pendingActions));
        return id;
    }

    /// <summary>Device-flow vocabulary throughout: pending → authorization_pending (with
    /// slow_down throttling), denied → access_denied, gone/expired → expired_token. A win
    /// consumes atomically — two concurrent polls cannot both mint.</summary>
    private async Task<AuthoritySet> RedeemApprovalAsync(
        string approvalId, string clientId, string subjectId, string requestHash, CancellationToken ct)
    {
        var key = Approval.Key(approvalId);
        var grant = await grantStore.GetAsync(key, ct);
        if (grant is null || grant.Type != Approval.GrantType)
            throw new ProtocolTokenException("expired_token", "approval not found or expired");
        if (grant.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new ProtocolTokenException("expired_token", "approval has expired");
        if (grant.ConsumedAt is not null)
            throw new ProtocolTokenException("invalid_grant", "approval has already been used");

        var data = Approval.Parse(grant.Data)
            ?? throw new ProtocolTokenException("expired_token", "approval not found or expired");

        if (!string.Equals(data.ClientId, clientId, StringComparison.Ordinal) ||
            !string.Equals(data.SubjectId, subjectId, StringComparison.Ordinal))
            throw new ProtocolTokenException("invalid_grant", "approval was issued to a different request");
        if (!string.Equals(data.RequestHash, requestHash, StringComparison.Ordinal))
            throw new ProtocolTokenException("invalid_grant", "approval does not match this request");

        switch (data.Status)
        {
            case ApprovalStatus.Denied:
                throw new ProtocolTokenException("access_denied", "the user denied the request");

            case ApprovalStatus.Pending:
                // RFC 8628 §3.5 slow_down, through the rate limiter keyed on the approval handle — the
                // poll writes NOTHING back. This is the same move the device flow already made
                // (Server/Endpoints/TokenEndpoint.cs), for the same two reasons.
                //
                // A poll used to persist LastPolledAt with an unconditional StoreAsync of the WHOLE
                // payload, Status included, that it had read moments earlier — so a poll racing the
                // user's decision wrote the stale `Pending` back over an approve or a DENY: the agent's
                // own polling undoing the answer it was waiting for. Re-reading first narrowed that
                // window but could not close it, because read-check-write is not atomic and IGrantStore
                // has no conditional write for the payload. And the throttle it bought did not survive
                // concurrency anyway: two parallel polls both read the old timestamp, both passed, and
                // both wrote, so the interval bound was defeated by the very traffic pattern it exists
                // to bound. The limiter's check-and-increment is atomic, so parallel polls spend one
                // shared budget — and it is keyed on the approval handle, so one agent's polling cannot
                // throttle another's.
                if (await PollLimiter.IsRateLimitedAsync(
                        $"approval-poll|{approvalId}", 1, TimeSpan.FromSeconds(Approval.PollIntervalSeconds), ct))
                    throw new ProtocolTokenException("slow_down",
                        "Polling too frequently. Increase your interval and try again.");

                throw new ApprovalPendingException(approvalId, Approval.PollIntervalSeconds);

            default:
                // Approved — consume atomically; the loser of a concurrent poll race gets
                // invalid_grant instead of a second token minted from the same approval.
                grant.Key = key;
                grant.ConsumedAt = DateTimeOffset.UtcNow;
                if (!await grantStore.TryMarkConsumedAsync(grant, ct))
                    throw new ProtocolTokenException("invalid_grant", "approval has already been used");
                return data.Slice;
        }
    }

    private static JsonElement? ToElement(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static IReadOnlyList<string>? StillHeld(IReadOnlyList<string>? held, IReadOnlyList<string> now) =>
        held?.Where(value => now.Contains(value, StringComparer.Ordinal)).ToList();

    private static IReadOnlyList<string>? ExtractStringList(
        IDictionary<string, object> claims, string name)
    {
        if (!claims.TryGetValue(name, out var value)) return null;
        var list = value switch
        {
            string s => [s],
            IEnumerable<object> items => items.OfType<string>().ToList(),
            _ => new List<string>(),
        };
        return list.Count > 0 ? list : null;
    }

    /// <summary>A single string-valued claim off a validated token, or null when absent or empty.</summary>
    private static string? ExtractString(IDictionary<string, object> claims, string name) =>
        claims.TryGetValue(name, out var value) && value is string { Length: > 0 } text ? text : null;

    /// <summary>
    /// The veto on an agent's mint. A hook refuses by throwing, so an <see cref="InvalidOperationException"/>
    /// from one is a refusal and not a failure of this server.
    /// </summary>
    private async Task RunAgentIssuanceGateAsync(TokenIssuanceContext context, CancellationToken ct)
    {
        try
        {
            await Hooks.RunOnTokenIssuingAsync(context, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new TokenRefusedException(ex.Message);
        }
    }

    /// <summary>
    /// The host's per-(user, client, request) veto, run immediately before an interactive grant mints
    /// anything. Throwing from <see cref="IAuthHook.OnTokenIssuingAsync"/> refuses the issuance.
    /// </summary>
    /// <remarks>
    /// There was no such gate on the interactive paths. <see cref="IAuthHook.OnTokenIssuedAsync"/> is
    /// documented "Throw to reject the token issuance" but the token endpoint calls it with a NULL
    /// subject — deliberately, since it fires before the grant is redeemed — so a host could refuse a
    /// client but never a user, and the one decision an authorization server is asked for most ("may
    /// THIS person have a token for THIS application right now") had nowhere to live.
    /// <see cref="IAuthHook.OnTokenIssuingAsync"/> did carry the subject, but fired from exactly two
    /// agentic mints, so it was unreachable for authorization_code, refresh_token and device_code — the
    /// three grants that issue tokens to actual people.
    /// <para>
    /// No interface change: <c>OnTokenIssuingAsync</c> is a default interface member, so every existing
    /// implementor that does not override it — which is all of them — stays a no-op and the two agentic
    /// call sites keep firing exactly as before, on exactly their own conditions.
    /// </para>
    /// <para>
    /// A hook that throws a <see cref="ProtocolTokenException"/> has named its own OAuth error and keeps
    /// it; anything else becomes <c>access_denied</c>, which is the accurate code for "the
    /// authorization server declined" and is what a relying party can act on. It is NOT
    /// <c>invalid_grant</c>: the grant is fine, the answer is no.
    /// </para>
    /// </remarks>
    private async Task RunIssuanceGateAsync(
        string clientId, OidcSubject? subject, string grantType, IReadOnlyList<string> scopes, CancellationToken ct)
    {
        // Nothing registered, nothing to run — and nothing allocated either, because this is the hot
        // path for every interactive token in the deployment.
        if (authHooks is null) return;

        try
        {
            await Hooks.RunOnTokenIssuingAsync(
                new TokenIssuanceContext(clientId, subject?.SubjectId, grantType, scopes, null)
                {
                    // A gate deciding "may this person have a token for this application" almost
                    // always needs the third term: which customer they are acting for.
                    OrganizationId = subject?.OrganizationId,
                    OrganizationSlug = subject?.OrganizationSlug,
                }, ct);
        }
        catch (ProtocolTokenException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogInformation(
                "Token issuance refused by a host hook. Client: {ClientId}, Subject: {SubjectId}, Grant: {GrantType}",
                clientId, subject?.SubjectId, grantType);
            throw new ProtocolTokenException("access_denied", ex.Message);
        }
    }

    public async Task<TokenResponse> HandleDeviceCodeAsync(
        OidcSubject subject,
        OAuthClient client,
        IReadOnlyList<string> scopes,
        CancellationToken ct = default)
    {
        var scopeList = scopes.ToList();

        await RunIssuanceGateAsync(
            client.ClientId, subject, GrantTypes.DeviceCode, scopeList, ct);

        var accessToken = await MintAccessTokenAsync(subject, client, scopeList, ct: ct);

        string? refreshToken = null;
        if (scopeList.Contains(StandardScopes.OfflineAccess) && client.AllowOfflineAccess)
        {
            refreshToken = await CreateRefreshTokenAsync(
                subject, client, scopeList, null, null,
                [new IssuedAccessToken { Jti = accessToken.Jti, ExpiresAt = accessToken.ExpiresAt }], fromDeviceFlow: true, ct);
        }

        string? idToken = null;
        if (scopeList.Contains(StandardScopes.OpenId))
        {
            idToken = await CreateIdTokenAsync(subject, client, scopeList, ct: ct);
        }

        logger.LogInformation(
            "Device code token issued for subject {SubjectId} via client {ClientId}",
            subject.SubjectId, client.ClientId);

        return new TokenResponse
        {
            AccessToken = accessToken.Token,
            RefreshToken = refreshToken,
            IdToken = idToken,
            ExpiresIn = accessToken.ExpiresInSeconds,
            Scope = string.Join(' ', scopeList)
        };
    }

    public async Task<bool> RevokeRefreshTokenAsync(string token, string clientId, CancellationToken ct = default)
    {
        var grant = await grantStore.GetAsync(token, ct);

        if (grant is null || grant.Type != "refresh_token")
            return false;

        if (!string.Equals(grant.ClientId, clientId, StringComparison.Ordinal))
            return false;

        // A rotated token names a chain whose live end is another row.
        var live = await ClaimLiveEndAsync(token, grant, ct);

        // RFC 7009 §2.1: an AS that supports access-token revocation SHOULD also invalidate the access
        // tokens issued under the same grant. This one does support it — IRevokedTokenStore is enforced
        // at userinfo, introspection, the JwtBearer scheme and the token-exchange subject check — so the
        // SHOULD is engaged. Before this, revocation killed the refresh token and left the access token
        // minted from it valid for up to AccessTokenLifetimeSeconds, so incident response silently
        // failed to do what the operator believed it had done.
        await GrantRevocation.RevokeTrackedAccessTokensAsync(revokedTokenStore, grant, logger, ct);

        // Only this token's own chain: the subject's other sign-ins at the client are untouched. A claim that was
        // lost and made again is made on a later read of the row, which may record access tokens the first did not.
        if (live is not null && !ReferenceEquals(live, grant))
            await GrantRevocation.RevokeTrackedAccessTokensAsync(revokedTokenStore, live, logger, ct);

        // The live end's row stays, marked revoked, until it expires: a retry of the token before it would otherwise
        // find its successor missing, which is what replay looks like. Only a presented token that is not that row goes.
        if (live?.Key != token)
            await grantStore.RemoveAsync(token, ct);

        logger.LogInformation("Refresh token revoked for client {ClientId}", clientId);
        return true;
    }

    /// <summary>
    /// Follows the successor links from a refresh token to the live end of its chain and claims that row with
    /// the same conditional mark a rotation takes, so the two cannot both succeed. The returned grant has its
    /// <see cref="PersistedGrant.Key"/> set. Null when the chain has no live end.
    /// </summary>
    /// <remarks>
    /// The claim writes <see cref="RefreshTokenData.Revoked"/> with the consumed mark, in the same conditional
    /// write. A refresh that meets the row is refused without being read as replay, and a revocation repeated
    /// after a failure takes the row as the live end and finishes the work.
    /// </remarks>
    private async Task<PersistedGrant?> ClaimLiveEndAsync(string key, PersistedGrant grant, CancellationToken ct)
    {
        var current = grant;
        var claimingSince = Clock.GetTimestamp();
        var lostClaims = 0;
        while (current is { Type: "refresh_token" })
        {
            if (current.ConsumedAt is null)
            {
                current.Key = key;
                current.ConsumedAt = DateTimeOffset.UtcNow;
                if (ReadRefreshTokenData(current) is { } claim)
                {
                    claim.Revoked = true;
                    current.Data = JsonSerializer.Serialize(claim, ProtocolJsonContext.Default.RefreshTokenData);
                }

                if (await grantStore.TryMarkConsumedAsync(current, ct))
                    return current;

                // Rotated, rewritten or removed since it was read: the re-read says which.
                await DelayBeforeRewriteAsync(++lostClaims, ct);
                if (Clock.GetElapsedTime(claimingSince) >= GrantWriteBudget)
                {
                    logger.LogWarning(
                        "A refresh token grant of client {ClientId} could not be claimed for revocation in {Seconds}s "
                        + "of trying; answering temporarily_unavailable. Nothing was revoked.",
                        grant.ClientId, GrantWriteBudget.TotalSeconds);
                    throw new GrantBusyException("The token could not be revoked just now. Send the request again.");
                }
            }
            else
            {
                var consumed = ReadRefreshTokenData(current);
                if (consumed is { Revoked: true })
                {
                    current.Key = key;
                    return current;
                }

                var successorKey = consumed?.SuccessorKey;
                if (string.IsNullOrEmpty(successorKey))
                    return null;

                key = successorKey;
            }

            current = await grantStore.GetAsync(key, ct);
        }

        return null;
    }

    /// <summary>The grant's refresh token data, or null where it cannot be read.</summary>
    private static RefreshTokenData? ReadRefreshTokenData(PersistedGrant grant)
    {
        try
        {
            return JsonSerializer.Deserialize(grant.Data, ProtocolJsonContext.Default.RefreshTokenData);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replay detection's response: ends the client's session-bound grants for the subject, and the access
    /// tokens they minted.
    /// </summary>
    private async Task RevokeRotationFamilyAsync(PersistedGrant grant, CancellationToken ct)
    {
        if (grant.SubjectId is null) return;

        // Reaches the successor's ACCESS tokens too, not only the refresh token family: an access token would
        // otherwise go on working for up to AccessTokenLifetimeSeconds.
        //
        // Scoped to the session-bound types rather than every grant for the pair: the user's standing agent
        // consent and any pending approvals are long-lived records of the user's decisions, not token
        // authority, and are kept.
        await GrantRevocation.RevokeClientGrantsAsync(
            grantStore, revokedTokenStore, grant.SubjectId, grant.ClientId,
            PersistedGrantTypes.SessionBound, logger, ct);
    }

    /// <summary>
    /// Drops access-token entries that have expired on their own and caps what remains, newest first.
    /// </summary>
    /// <remarks>
    /// An expired jti needs no revocation entry — every enforcement point already rejects the token on
    /// <c>exp</c> — so pruning here is what keeps the tracked set at one or two entries in steady
    /// state instead of growing with the family's 30-day absolute life. Returns null rather than an
    /// empty list so grants that track nothing serialize without the member.
    /// </remarks>
    private static List<IssuedAccessToken>? PruneAccessTokens(
        IEnumerable<IssuedAccessToken>? tokens, DateTimeOffset now)
    {
        if (tokens is null) return null;

        var live = tokens
            .Where(t => t.ExpiresAt > now)
            .OrderByDescending(t => t.ExpiresAt)
            .Take(RefreshTokenData.MaxTrackedAccessTokens)
            .ToList();

        return live.Count > 0 ? live : null;
    }

    private static string GenerateRefreshTokenHandle()
    {
        var bytes = RandomNumberGenerator.GetBytes(RefreshTokenSizeBytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>
    /// The OIDC Core §5.4 standard claim sets, gated on the scopes that release them.
    /// </summary>
    /// <remarks>
    /// Shared by the id_token and the access token, because <c>/connect/userinfo</c> in this host answers from
    /// the ACCESS token — "userinfo returns whatever claims the access token carried … relying parties should
    /// call userinfo for a snapshot, not fresh re-resolution" — and the mint path never wrote any of them. So
    /// its <c>CopyIfScoped("email", …)</c> / <c>CopyIfScoped("profile", …)</c> lines had nothing to copy: the
    /// endpoint returned <c>sub</c> and nothing else, while discovery advertised the full set. Those lines only
    /// make sense if the claims are on the token, which is the design this restores.
    /// <para>
    /// One projection rather than two, so the id_token and userinfo cannot answer differently about the same
    /// subject and scopes — a client comparing them would otherwise see a name in the id_token and silence
    /// from userinfo with no way to tell which was authoritative.
    /// </para>
    /// <para>
    /// The gating is unchanged and is what bounds the exposure: nothing is released for a scope the client was
    /// not granted, so a resource server sees exactly what the user consented to and no more.
    /// </para>
    /// </remarks>
    private static void AddScopedIdentityClaims(
        Dictionary<string, object> claims, OidcSubject subject, IReadOnlyList<string> scopeList, bool always)
    {
        if (always || scopeList.Contains(StandardScopes.Email))
        {
            if (!string.IsNullOrEmpty(subject.Email))
                claims["email"] = subject.Email;

            claims["email_verified"] = subject.EmailVerified;
        }

        if (always || scopeList.Contains(StandardScopes.Profile))
        {
            if (!string.IsNullOrEmpty(subject.GivenName))
                claims["given_name"] = subject.GivenName;

            if (!string.IsNullOrEmpty(subject.FamilyName))
                claims["family_name"] = subject.FamilyName;

            var fullName = subject.Name ?? BuildFullName(subject.GivenName, subject.FamilyName);
            if (!string.IsNullOrEmpty(fullName))
                claims["name"] = fullName;

            if (!string.IsNullOrEmpty(subject.Locale))
                claims["locale"] = subject.Locale;

            // Only the NAME is profile data. It is presentation — what a screen renders — and nothing
            // should authorise on it, so it keeps the profile gate the other two have left.
            if (!string.IsNullOrEmpty(subject.OrganizationName))
                claims["org_name"] = subject.OrganizationName;
        }

        // org_id and org_slug are UNGATED, deliberately, and they are the only identity claims here
        // that are.
        //
        // They are not profile data. They say which customer this token may act for, and that is the
        // first thing a multi-customer resource server has to check — before it has decided whether it
        // cares about a name or an email, and often on a token that asked for neither. Under the
        // profile gate an API-only client requesting `openid` alone got a token with no organization on
        // it at all, which a resource server reads as "belongs to nobody": either it refuses a
        // legitimate caller, or it treats the token as unscoped and serves every customer's data from
        // it. The second failure is silent and is the one that matters.
        //
        // Releasing them ungated discloses nothing the client did not already establish — it chose the
        // organization, or it is restricted to one — and both values are already reserved names that no
        // scope's UserClaims and no custom attribute can forge. An account with no organization emits
        // neither, so a token that carried no organization claims before carries none now.
        if (!string.IsNullOrEmpty(subject.OrganizationId))
            claims["org_id"] = subject.OrganizationId;

        // Present only when the organization is a real record rather than the bare id an account
        // carried before organizations existed, so a relying party can read "org_slug is absent" as
        // "there is no slug" rather than "the server declined to tell you".
        if (!string.IsNullOrEmpty(subject.OrganizationSlug))
            claims["org_slug"] = subject.OrganizationSlug;

        // §5.4 assigns the phone claims their own scope. They rode `profile` before, which is both the wrong
        // binding and one the user was never shown.
        if ((always || scopeList.Contains(StandardScopes.Phone)) && !string.IsNullOrEmpty(subject.Phone))
            claims["phone_number"] = subject.Phone;
    }

    private static string? BuildFullName(string? firstName, string? lastName)
    {
        return (firstName, lastName) switch
        {
            (not null, not null) => $"{firstName} {lastName}",
            (not null, null) => firstName,
            (null, not null) => lastName,
            _ => null
        };
    }

    private async Task<HashSet<string>> GetAllowedCustomClaimNamesAsync(
        IEnumerable<string> scopes, CancellationToken ct)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scopeName in scopes)
        {
            if (scopeName is StandardScopes.OpenId or StandardScopes.Profile
                or StandardScopes.Email or StandardScopes.OfflineAccess)
                continue;

            var scope = await scopeStore.GetAsync(scopeName, ct);
            if (scope is null) continue;

            foreach (var claim in scope.UserClaims)
                allowed.Add(claim);
        }
        return allowed;
    }

    private static void MergeCustomClaims(
        IDictionary<string, object> claims,
        IEnumerable<KeyValuePair<string, string>>? source,
        HashSet<string> allowedNames,
        bool overwriteExisting)
    {
        if (source is null) return;
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrEmpty(key)) continue;
            if (ReservedClaimNames.Contains(key)) continue;
            if (!allowedNames.Contains(key)) continue;
            if (!overwriteExisting && claims.ContainsKey(key)) continue;
            claims[key] = value;
        }
    }
}
