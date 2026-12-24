using System.Collections.Concurrent;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Server.Services;

/// <summary>An external bearer that fits a configured issuer's template, before anything about it is trusted.</summary>
public sealed record ScimExternalBearer(string Token, JsonWebToken Unverified, IReadOnlyList<ScimExternalIssuerOptions> Issuers);

/// <summary>What became of an external bearer.</summary>
/// <param name="Organization">The organisation it provisions, when accepted.</param>
/// <param name="Unavailable">
/// Nothing could be decided, because the issuer's keys or a store could not be read. Never true of a token
/// that was looked at and refused.
/// </param>
public sealed record ScimExternalResult(Organization? Organization, bool Unavailable)
{
    internal static readonly ScimExternalResult Refused = new(null, false);
    internal static readonly ScimExternalResult CannotTell = new(null, true);
}

/// <summary>
/// Validates an identity provider's own access token as a SCIM credential and resolves the organisation
/// whose settings hold its tenant.
/// </summary>
/// <remarks>
/// <see cref="Oidc.OidcDiscoveryClient"/> does not fit: it requires the metadata to name one exact issuer,
/// and a multi-tenant provider's common document names a template. The signing keys are cached here by
/// metadata address. The tenant-to-organisation answer is not cached at all, so a change to an
/// organisation's settings applies on every node with the next request.
/// <para>
/// Nothing of a token is logged but the issuer's configured name and, once the signature has verified, the
/// tenant. Library exception messages quote token parts, so none is logged either.
/// </para>
/// </remarks>
public sealed class ScimExternalTokenValidator(
    IOptions<ScimOptions> options,
    IOptions<CacheOptions> cacheOptions,
    IHttpClientFactory httpClientFactory,
    ILogger<ScimExternalTokenValidator> logger,
    OutboundAllowlist? allowlist = null,
    TimeProvider? timeProvider = null)
{
    // Asymmetric only: with a symmetric algorithm the published key would be the signing secret.
    private static readonly string[] Algorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
    ];

    // Anyone can send a token naming a key that does not exist, or keep sending one while the issuer is
    // down. Neither may turn into a request to the issuer more often than this.
    private static readonly TimeSpan BetweenRefetches = TimeSpan.FromSeconds(30);

    // How long keys that can no longer be refreshed are still used.
    private static readonly TimeSpan StaleFor = TimeSpan.FromHours(24);

    private const int MaxTokenLength = 16 * 1024;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, KeyCache> _keys = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a bearer is worth validating: three parts, and an unread <c>iss</c> that fits a configured
    /// issuer's template. Anything else is an unknown token.
    /// </summary>
    public ScimExternalBearer? Match(string token)
    {
        var configured = options.Value.ExternalIssuers;
        if (configured.Count == 0 || token.Length > MaxTokenLength || token.Count(c => c == '.') != 2)
            return null;

        JsonWebToken unverified;
        string issuer;
        try
        {
            unverified = new JsonWebToken(token);
            issuer = unverified.Issuer;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException or SecurityTokenException)
        {
            return null;
        }

        var fitting = configured.Where(c => Fits(c.Issuer, issuer)).ToList();
        return fitting.Count == 0 ? null : new ScimExternalBearer(token, unverified, fitting);
    }

    public async Task<ScimExternalResult> ValidateAsync(
        ScimExternalBearer bearer, IOrganizationStore organizations, CancellationToken ct)
    {
        var unavailable = false;
        foreach (var issuer in bearer.Issuers)
        {
            // Refused before any key is fetched: no configured key could make such a token acceptable.
            if (!Algorithms.Contains(bearer.Unverified.Alg, StringComparer.Ordinal))
            {
                Refuse(issuer, "unsupported algorithm");
                continue;
            }

            var keys = await KeysAsync(issuer, bearer.Unverified.Kid, ct);
            if (keys is null)
            {
                unavailable = true;
                continue;
            }

            var tenantId = await VerifyAsync(bearer.Token, issuer, keys);
            if (tenantId is null) continue;

            Organization? organization;
            try
            {
                organization = await organizations.FindByScimTenantAsync(issuer.Name, tenantId, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "SCIM organization lookup failed for issuer {Issuer}, tenant {Tenant}",
                    issuer.Name, LogSafe.Text(tenantId));
                unavailable = true;
                continue;
            }

            if (organization is not null)
                return new ScimExternalResult(organization, false);

            logger.LogWarning("SCIM authentication failed: no organization holds tenant {Tenant} of issuer {Issuer}",
                LogSafe.Text(tenantId), issuer.Name);
        }

        return unavailable ? ScimExternalResult.CannotTell : ScimExternalResult.Refused;
    }

    /// <summary>The token's tenant id when every check passes, else null.</summary>
    private async Task<string?> VerifyAsync(string token, ScimExternalIssuerOptions issuer, IReadOnlyList<SecurityKey> keys)
    {
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            // The issuer is compared below, against the token's own tenant.
            ValidateIssuer = false,
            ValidateAudience = true,
            ValidAudiences = issuer.Audiences,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidAlgorithms = Algorithms,
            IssuerSigningKeys = keys,
        });
        if (!result.IsValid || result.SecurityToken is not JsonWebToken verified)
            return Refuse(issuer, "signature, audience or lifetime");

        if (!verified.TryGetPayloadValue<object>(issuer.TenantClaim, out var tenant)
            || verified.Claims.Count(c => c.Type == issuer.TenantClaim) != 1
            || Text(tenant) is not { Length: > 0 } tenantId)
            return Refuse(issuer, "no tenant claim");

        var expected = issuer.Issuer.Replace(ScimOptionsValidator.TenantPlaceholder, tenantId, StringComparison.Ordinal);
        if (!string.Equals(verified.Issuer, expected, StringComparison.Ordinal))
            return Refuse(issuer, "issuer does not match the tenant");

        if (!issuer.AllowDelegatedTokens && verified.Claims.Any(c => c.Type == "scp"))
            return Refuse(issuer, "delegated token");
        // Neither does an ID token, nor every provider's access token for a person.
        if (!issuer.AllowDelegatedTokens && !IsAnApplications(verified))
            return Refuse(issuer, "not an application's token");

        foreach (var (type, value) in issuer.RequiredClaims)
        {
            if (!verified.Claims.Any(c => c.Type == type && string.Equals(c.Value, value, StringComparison.Ordinal)))
                return Refuse(issuer, "a required claim");
        }

        return tenantId;
    }

    // Naming a client (Entra's appid or azp, RFC 9068's client_id) does not make a token that client's own: a person's
    // names it too. Entra's idtyp says outright. Otherwise the subject has to be nobody else: none, a client named, or,
    // as Entra's application-only token has it, the oid. That last only without a scope. A nonce is a sign-in's.
    private static bool IsAnApplications(JsonWebToken token)
    {
        if (token.Claims.Any(c => c.Type == "nonce")) return false;
        if (token.Claims.Any(c => c.Type == "idtyp" && c.Value == "app")) return true;

        var clients = token.Claims.Where(c => c.Type is "appid" or "azp" or "client_id").Select(c => c.Value).ToList();
        var subject = token.Claims.FirstOrDefault(c => c.Type == "sub")?.Value;
        return clients.Count > 0
            && (subject is null
                || clients.Contains(subject, StringComparer.Ordinal)
                || (token.Claims.All(c => c.Type != "scope")
                    && token.Claims.Any(c => c.Type == "oid" && c.Value == subject)));
    }

    private static string? Text(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    private string? Refuse(ScimExternalIssuerOptions issuer, string reason)
    {
        logger.LogWarning("SCIM authentication failed: token of issuer {Issuer} refused ({Reason})", issuer.Name, reason);
        return null;
    }

    private static bool Fits(string template, string issuer)
    {
        var at = template.IndexOf(ScimOptionsValidator.TenantPlaceholder, StringComparison.Ordinal);
        if (at < 0) return false;

        var prefix = template[..at];
        var suffix = template[(at + ScimOptionsValidator.TenantPlaceholder.Length)..];
        if (issuer.Length <= prefix.Length + suffix.Length
            || !issuer.StartsWith(prefix, StringComparison.Ordinal)
            || !issuer.EndsWith(suffix, StringComparison.Ordinal))
            return false;

        return !issuer[prefix.Length..^suffix.Length].Contains('/');
    }

    private sealed record KeySet(IReadOnlyList<SecurityKey> Keys, DateTimeOffset FetchedAt)
    {
        public bool Has(string? kid) => string.IsNullOrEmpty(kid) || Keys.Any(k => k.KeyId == kid);
    }

    private sealed class KeyCache
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile KeySet? Current;
        public DateTimeOffset FailedAt = DateTimeOffset.MinValue;
        public DateTimeOffset RefetchedForKeyAt = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// The issuer's keys, fetched again when they are old or when <paramref name="kid"/> is not among them.
    /// Null when the keys needed to judge the token cannot be had.
    /// </summary>
    private async Task<IReadOnlyList<SecurityKey>?> KeysAsync(
        ScimExternalIssuerOptions issuer, string? kid, CancellationToken ct)
    {
        var cache = _keys.GetOrAdd(issuer.MetadataAddress, _ => new KeyCache());
        var lifetime = TimeSpan.FromMinutes(cacheOptions.Value.OidcDiscoveryCacheMinutes);

        // A request whose key is cached and current never waits on another's fetch.
        var set = cache.Current;
        if (set is not null && _clock.GetUtcNow() - set.FetchedAt < lifetime && set.Has(kid))
            return set.Keys;

        await cache.Gate.WaitAsync(ct);
        try
        {
            var now = _clock.GetUtcNow();
            set = cache.Current;
            var current = set is not null && now - set.FetchedAt < lifetime;
            if (current && set!.Has(kid))
                return set.Keys;

            var failedLately = now - cache.FailedAt < BetweenRefetches;
            if (current)
            {
                // Current keys without this one. Ask the issuer once; within the interval after that the
                // keys in hand stand as its answer, unless the asking is what failed.
                if (now - cache.RefetchedForKeyAt < BetweenRefetches)
                    return failedLately ? null : set!.Keys;
                cache.RefetchedForKeyAt = now;
            }
            else if (failedLately)
            {
                return Stale(set, kid, now);
            }

            try
            {
                // Not the request's token: an abandoned request must not record the issuer as down.
                var fetched = await FetchAsync(issuer.MetadataAddress);
                cache.Current = new KeySet(fetched, now);
                cache.FailedAt = DateTimeOffset.MinValue;
                return fetched;
            }
            catch (Exception ex)
            {
                cache.FailedAt = now;
                logger.LogError(ex, "Could not fetch the signing keys of SCIM issuer {Issuer}", issuer.Name);
                return Stale(set, kid, now);
            }
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    private static IReadOnlyList<SecurityKey>? Stale(KeySet? set, string? kid, DateTimeOffset now) =>
        set is not null && set.Has(kid) && now - set.FetchedAt < StaleFor ? set.Keys : null;

    private async Task<IReadOnlyList<SecurityKey>> FetchAsync(string metadataAddress)
    {
        var client = httpClientFactory.CreateClient("OidcDiscovery");

        // The client's timeout ends with a response's headers, and the bodies are read after them. The fetch holds
        // the issuer's gate, so it has a deadline of its own, on all of it, as long as the client's timeout.
        using var deadline = new CancellationTokenSource(client.Timeout);

        var metadata = await SafeOutboundHttp.GetStringAsync(client, metadataAddress, ct: deadline.Token, allowlist: allowlist);
        string? jwksUri;
        using (var document = JsonDocument.Parse(metadata))
            jwksUri = document.RootElement.GetProperty("jwks_uri").GetString();

        // As the metadata address itself: the keys are what every token is trusted on.
        if (!Uri.TryCreate(jwksUri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("The metadata document's jwks_uri is not an https URL.");

        var jwks = await SafeOutboundHttp.GetStringAsync(client, jwksUri, ct: deadline.Token, allowlist: allowlist);
        List<SecurityKey> keys =
        [
            .. new JsonWebKeySet(jwks).Keys.Where(k =>
                k.Kty is JsonWebAlgorithmsKeyTypes.RSA or JsonWebAlgorithmsKeyTypes.EllipticCurve && k.Use != "enc"),
        ];

        return keys.Count > 0 ? keys : throw new InvalidOperationException("The issuer published no signing keys.");
    }
}
