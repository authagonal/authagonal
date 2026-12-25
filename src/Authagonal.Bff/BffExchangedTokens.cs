using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace Authagonal.Bff;

/// <summary>An exchanged token, or why there is none: refused, or (<paramref name="Unavailable"/>) not to be had
/// just now.</summary>
internal readonly record struct BffExchange(string? Token, bool Unavailable = false);

/// <summary>
/// Mints and caches RFC 8693 context-bound tokens for a BFF session: the session's access token is
/// exchanged (with host extension params such as <c>project_id</c>) for a downscoped token, cached
/// per (session, params) in the shared distributed cache for the exchanged token's remaining
/// lifetime. Used by the ws-ticket endpoint and the token-injecting proxy — the browser never sees
/// either token. Only an answer from the token endpoint is remembered; a refusal or a failure is asked again.
/// </summary>
internal sealed class BffExchangedTokens(
    ITokenClient tokenClient,
    IBffTenantResolver tenants,
    IDistributedCache cache,
    ILogger<BffExchangedTokens> logger)
{
    // Skew between the exchanged token's expiry and the cache entry so a just-served cached token
    // is never already dead on arrival at the upstream.
    private static readonly TimeSpan CacheSkew = TimeSpan.FromSeconds(30);

    /// <summary>What a caller is told to wait after an exchange that could not be done.</summary>
    public const int RetryAfterSeconds = 5;

    public Task<BffExchange> GetOrExchangeAsync(
        BffSession session,
        string accessToken,
        IReadOnlyDictionary<string, string> extraParameters,
        CancellationToken ct) =>
        // The cache key holds the session id, so a failure of the cache leaves with its reference instead.
        BffSessionRef.CallAsync(
            session.SessionId, () => ReadOrExchangeAsync(session, accessToken, extraParameters, ct));

    private async Task<BffExchange> ReadOrExchangeAsync(
        BffSession session,
        string accessToken,
        IReadOnlyDictionary<string, string> extraParameters,
        CancellationToken ct)
    {
        var key = CacheKey(session.SessionId, extraParameters);
        var cached = await cache.GetStringAsync(key, ct);
        if (cached is not null)
            return new BffExchange(cached);

        var tenant = await tenants.ResolveAsync(session.TenantKey, ct);
        if (tenant is null)
            return new BffExchange(null);

        try
        {
            var result = await tokenClient.ExchangeTokenAsync(tenant, accessToken, extraParameters, scope: null, ct);
            var ttl = TimeSpan.FromSeconds(result.ExpiresIn) - CacheSkew;
            if (ttl > TimeSpan.FromSeconds(5))
                await cache.SetStringAsync(key, result.AccessToken,
                    new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, ct);
            return new BffExchange(result.AccessToken);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && MayPass(ex))
        {
            logger.LogWarning(
                BffSessionRef.Scrub(ex, session.SessionId), // the cache key holds the session id
                "BFF context-token exchange could not be completed for session {SessionRef}.",
                BffSessionRef.Of(session.SessionId));
            return new BffExchange(null, Unavailable: true);
        }
        catch (BffTokenException ex)
        {
            // A refusal (invalid_target is the transformer saying no to that context) or a misconfiguration;
            // neither is cured by retrying, so the caller surfaces 403.
            logger.LogWarning(
                "BFF context-token exchange refused for session {SessionRef}: status {Status}, error {Error}: {Message}",
                BffSessionRef.Of(session.SessionId), ex.StatusCode, ex.Error, ex.Message);
            return new BffExchange(null);
        }
    }

    /// <summary>True when the same request may succeed later: no answer (network, timeout), a server or throttling
    /// status, or a success whose body could not be read.</summary>
    private static bool MayPass(Exception ex) => ex switch
    {
        BffTokenException t => t.StatusCode is >= 500 or 408 or 429 or (>= 200 and < 300),
        HttpRequestException or TimeoutException or OperationCanceledException or JsonException or IOException => true,
        // How ConfigurationManager reports a discovery document it could not fetch. A document refused by
        // BffOidcConfig.Validate has no inner exception.
        InvalidOperationException { InnerException: IOException or HttpRequestException } => true,
        _ => false,
    };

    private static string CacheKey(string sessionId, IReadOnlyDictionary<string, string> extraParameters)
    {
        var parts = extraParameters.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}={kv.Value}");
        return $"agbff:xt:{sessionId}:{string.Join('&', parts)}";
    }
}
