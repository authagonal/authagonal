using System.Collections.Concurrent;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services;

public sealed class DynamicCorsPolicyProvider : ICorsPolicyProvider
{
    /// <summary>
    /// Cluster topic carrying the cache key of a tenant whose client-derived origins have changed.
    /// </summary>
    /// <remarks>
    /// Invalidation is how a disabled client's origin stops being honoured at once. It is not the only way:
    /// an entry is never served once it is <c>Cache:CorsCacheMinutes</c> (5 by default) old, which covers a
    /// client written without an announcement and a node the announcement did not reach — every other node,
    /// when no clustering backend is configured.
    /// </remarks>
    public const string InvalidationTopic = "cors.origins.changed";

    private readonly IConfiguration configuration;
    private readonly IOptions<CacheOptions> cacheOptions;
    private readonly ILogger<DynamicCorsPolicyProvider> logger;

    /// <summary>The clock cached entries are aged against.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    public DynamicCorsPolicyProvider(
        IConfiguration configuration,
        IOptions<CacheOptions> cacheOptions,
        ILogger<DynamicCorsPolicyProvider> logger,
        Authagonal.Core.Clustering.IClusterEventBus clusterEvents)
    {
        this.configuration = configuration;
        this.cacheOptions = cacheOptions;
        this.logger = logger;

        // Never unsubscribed: this provider is a singleton for the lifetime of the host, and the bus
        // outlives it.
        clusterEvents.Subscribe(InvalidationTopic, (payload, cancellation) =>
        {
            Invalidate(System.Text.Encoding.UTF8.GetString(payload.Span));
            return Task.CompletedTask;
        });

        if (cacheOptions.Value.CorsCacheMinutes > CacheOptions.DefaultCorsCacheMinutes)
        {
            logger.LogWarning(
                "Cache:CorsCacheMinutes is {Minutes}. A node that misses an invalidation goes on allowing a "
                + "disabled client's CORS origin for that long.", cacheOptions.Value.CorsCacheMinutes);
        }
    }

    /// <summary>
    /// Tells every node to drop <paramref name="tenant"/>'s cached origins. Call after any write that
    /// can change a client's <c>AllowedCorsOrigins</c> or its <c>Enabled</c> flag.
    /// </summary>
    public static Task InvalidateAsync(
        Authagonal.Core.Clustering.IClusterEventBus clusterEvents,
        ITenantContext? tenant,
        CancellationToken ct = default)
        => clusterEvents.PublishAsync(
            InvalidationTopic,
            System.Text.Encoding.UTF8.GetBytes(CacheKeyFor(tenant)),
            ct);

    private static string CacheKeyFor(ITenantContext? tenant)
        => $"{tenant?.TenantId ?? "default"}|{tenant?.Env ?? ""}";

    /// <summary>
    /// Waits between further attempts to publish an invalidation that could not be published. They add up to
    /// less than the default maximum age of an entry, after which the announcement no longer matters.
    /// </summary>
    private static readonly TimeSpan[] RepublishDelays =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120),
    ];

    /// <summary>
    /// <see cref="InvalidateAsync"/> for the client-write paths: it never fails the write that has already
    /// happened. The node that took the write drops its own answer first, so it does not depend on the
    /// announcement. A publish that fails is logged and attempted again in the background.
    /// </summary>
    internal static async Task InvalidateAfterWriteAsync(HttpContext http, CancellationToken ct)
    {
        var logger = http.RequestServices.GetRequiredService<ILogger<DynamicCorsPolicyProvider>>();
        try
        {
            // Taken now: the tenant context belongs to the request, and the retries outlive it.
            var key = CacheKeyFor(http.RequestServices.GetService<ITenantContext>());
            (http.RequestServices.GetService<ICorsPolicyProvider>() as DynamicCorsPolicyProvider)?.Invalidate(key);

            // Resolved from the request scope rather than taken as a handler parameter: an embedding
            // host maps these endpoints into its own pipeline, and a minimal-API parameter it has not
            // registered is inferred as a BODY parameter, which 400s the route before the handler runs.
            if (http.RequestServices.GetService<Authagonal.Core.Clustering.IClusterEventBus>() is not { } bus)
                return;

            try
            {
                await bus.PublishAsync(InvalidationTopic, System.Text.Encoding.UTF8.GetBytes(key), ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not announce a CORS origin change for {CacheKey}; retrying", key);
                _ = RepublishAsync(bus, key, logger);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not announce a CORS origin change; nodes pick it up when their cached entry ages out");
        }
    }

    private static async Task RepublishAsync(
        Authagonal.Core.Clustering.IClusterEventBus bus, string key, ILogger logger)
    {
        Exception? last = null;
        foreach (var delay in RepublishDelays)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            try
            {
                await bus.PublishAsync(InvalidationTopic, System.Text.Encoding.UTF8.GetBytes(key)).ConfigureAwait(false);
                logger.LogInformation("Announced the CORS origin change for {CacheKey}", key);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        logger.LogError(last,
            "Gave up announcing a CORS origin change for {CacheKey}; nodes pick it up when their cached entry ages out", key);
    }

    /// <summary>
    /// One gate PER cache key, not one for the whole process.
    /// </summary>
    /// <remarks>
    /// A single process-wide semaphore was held across an unpaged full scan of a tenant's client
    /// table, with no timeout, on the CORS middleware path — which runs for every request. One tenant
    /// with a large client table (or a slow store) therefore stalled CORS resolution for every other
    /// tenant on the node, and a store that hung stalled it indefinitely.
    /// </remarks>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>
    /// Per-(tenant, env) cache.
    /// </summary>
    /// <remarks>
    /// It was keyed on tenant alone. Env is a first-class isolation boundary — every store threads it
    /// into the partition key, and a tenant's sandbox envs have their own client records — so the
    /// origins list was built from an env-scoped scan and then cached under a key that did not name
    /// the env. Whichever env warmed the entry first served its origins to all of them, which for a
    /// credentialed policy means a sandbox origin could be honoured against production.
    /// </remarks>
    private readonly ConcurrentDictionary<string, (string[] Origins, DateTimeOffset ReadAt)> _cache = new(StringComparer.Ordinal);

    // How often each key has been invalidated, so that a list read before an invalidation arrived is not
    // cached after it. Guarded, with the writes to _cache, by _invalidationLock.
    private readonly Dictionary<string, long> _invalidationCounts = new(StringComparer.Ordinal);
    private readonly Lock _invalidationLock = new();
    private long _clearCount;

    // When each key's last read failed, and the stamp it was read under, so that a failing store is not read
    // again by every request. Written inside the key's gate.
    private readonly ConcurrentDictionary<string, (long At, (long, long) Stamp)> _failedScans = new(StringComparer.Ordinal);

    // Each key's last read that was not cached because it was invalidated while it ran: when it finished, the stamp
    // it was read under, and what it read. Only requests that were waiting for it use it. Written inside the
    // key's gate.
    private readonly ConcurrentDictionary<string, (long At, (long Clears, long Invalidations) Stamp, string[] Origins)>
        _uncachedReads = new(StringComparer.Ordinal);

    /// <summary>
    /// Drops this node's answer for <paramref name="key"/> (every answer, for an empty one), and keeps a list
    /// that is being read now from being cached.
    /// </summary>
    private void Invalidate(string key)
    {
        lock (_invalidationLock)
        {
            if (key.Length == 0)
            {
                _clearCount++;
                _cache.Clear();
            }
            else
            {
                _invalidationCounts[key] = _invalidationCounts.GetValueOrDefault(key) + 1;
                _cache.TryRemove(key, out _);
            }
        }
    }

    private (long Clears, long Invalidations) InvalidationStamp(string key)
    {
        lock (_invalidationLock)
            return (_clearCount, _invalidationCounts.GetValueOrDefault(key));
    }

    /// <summary>The age past which an entry is not served at all.</summary>
    private TimeSpan MaxAge => TimeSpan.FromMinutes(Math.Max(0, cacheOptions.Value.CorsCacheMinutes));

    /// <summary>
    /// The age at which an entry is read again. Short of <see cref="MaxAge"/> by up to a minute, so that a
    /// store fault at that moment is answered from the entry rather than by dropping every client's origin.
    /// </summary>
    private TimeSpan RefreshAge => MaxAge - TimeSpan.FromTicks(Math.Min(TimeSpan.TicksPerMinute, MaxAge.Ticks / 5));

    /// <summary>
    /// How long the client-table scan may take before the cached (or static) answer is used instead.
    /// CORS resolution sits in front of every request; it must not be the thing that hangs.
    /// </summary>
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long after a failed read the entry is served without trying again. Only while there is an entry young
    /// enough to serve: without one, only the requests that were already waiting share the failure.
    /// </summary>
    private static readonly TimeSpan ScanRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Path prefixes where a CLIENT-registered origin may be honoured: the OAuth/OIDC protocol surface a
    /// browser-based relying party legitimately calls cross-origin.
    /// </summary>
    /// <remarks>
    /// A whitelist, deliberately. This provider ignores <c>policyName</c> and <c>app.UseCors()</c> is called
    /// with none, so whatever it returns applies to EVERY endpoint — previously including the
    /// cookie-authenticated interactive-auth API. Since the policy also sets <c>AllowCredentials</c>, any
    /// origin a client registered could read authenticated responses from <c>/api/auth/*</c>, which covers
    /// the account and consent APIs and <c>POST /api/auth/mfa/recovery/generate</c> — an endpoint that
    /// returns plaintext recovery codes. Dynamic client registration let an anonymous registrant add an
    /// origin to that list, so the whole chain was reachable without credentials.
    /// </remarks>
    private static readonly string[] ClientOriginPathPrefixes =
    [
        "/connect/",        // token, userinfo, revocation, introspection, endsession
        "/.well-known/",    // discovery, jwks
    ];

    /// <summary>
    /// Path prefixes no CREDENTIALED cross-origin policy may cover, whoever configured the origin.
    /// </summary>
    /// <remarks>
    /// The scoping above was applied to client-registered origins and NOT to the operator's
    /// <c>AllowedCorsOrigins</c>, which were returned verbatim for every path — so the exact sink the
    /// comment above names as the thing being protected, <c>POST /api/auth/mfa/recovery/generate</c>
    /// returning plaintext recovery codes, stayed fully readable by any origin an operator listed. That is
    /// not a hypothetical list: the shipped <c>appsettings.json</c> seeded it with
    /// <c>http://localhost:3000</c>, and <c>.dockerignore</c> re-admits <c>appsettings.json</c> into the
    /// published image, so a deployment that never set the key granted a credentialed origin to anything the
    /// victim's browser could reach on port 3000.
    /// <para>
    /// An operator origin is still honoured here WITHOUT credentials, because a relying party legitimately
    /// reads public metadata cross-origin and `AllowCredentials` is the part that makes an ambient session
    /// readable. The interactive surface is first-party by construction: it is driven by the login app on
    /// this same origin, which needs no CORS grant at all.
    /// </para>
    /// </remarks>
    private static readonly string[] NeverCredentialedPathPrefixes =
    [
        "/api/auth/",   // account, session, profile, and the MFA setup group
        "/api/v1/",     // admin API
        "/scim/",       // provisioning
        "/consent",     // consent grants and their revocation
        "/approvals",   // just-in-time agent approvals
    ];

    public async Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        var path = context.Request.Path.Value ?? "";
        var clientOriginsAllowed = ClientOriginPathPrefixes.Any(
            p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        var origins = await GetAllowedOriginsAsync(context, includeClientOrigins: clientOriginsAllowed);

        // Whether this path may carry credentials at all. See NeverCredentialedPathPrefixes.
        var allowCredentials = !NeverCredentialedPathPrefixes.Any(
            p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        var requestOrigin = context.Request.Headers.Origin.ToString();

        // A host that serves tenant-built login screens vouches for the origins they are served from, which
        // is knowledge this library does not have — see IInteractiveCorsOriginPolicy. Consulted only for the
        // interactive prefixes, only when the closed default would otherwise refuse, and it decides BOTH
        // halves: without membership in the origin set the request is refused before credentials matter.
        //
        // The grant covers THIS origin and no other. Adding it to the pooled list instead would hand
        // AllowCredentials on this surface to every statically configured origin as well, which is the hole
        // NeverCredentialedPathPrefixes exists to close.
        if (!allowCredentials && IsValidOrigin(requestOrigin))
        {
            var hostPolicy = context.RequestServices.GetService<IInteractiveCorsOriginPolicy>();
            if (hostPolicy is not null && await hostPolicy.IsAllowedAsync(context, requestOrigin, path))
            {
                return new CorsPolicyBuilder()
                    .WithOrigins(requestOrigin)
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials()
                    .Build();
            }
        }

        if (origins.Length == 0)
            return null;

        if (string.IsNullOrEmpty(requestOrigin) ||
            !origins.Contains(requestOrigin, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var policyBuilder = new CorsPolicyBuilder();

        policyBuilder
            .WithOrigins(origins)
            .AllowAnyHeader()
            .AllowAnyMethod();

        // AllowCredentials is what turns a cross-origin read into a read of the VICTIM's session, so it is
        // granted per path rather than unconditionally. Without it the browser withholds the cookie and
        // refuses to surface the response, which is the right answer for the interactive surface: that
        // surface is driven by the first-party login app on this same origin and needs no CORS grant.
        if (allowCredentials)
            policyBuilder.AllowCredentials();

        return policyBuilder.Build();
    }

    /// <summary>
    /// True for a syntactically valid Origin: an absolute http(s) URI with no path, query or fragment.
    /// </summary>
    /// <remarks>
    /// Dynamic registration stored <c>allowed_cors_origins</c> with no validation at all, and the
    /// browser compares Origin headers by exact string — so anything that is not an origin is either
    /// inert configuration that looks live, or an attempt to smuggle a wildcard into a policy that
    /// also sets AllowCredentials.
    /// </remarks>
    internal static bool IsValidOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (uri.AbsolutePath != "/") return false;

        // The browser sends the origin without a trailing slash, and matching is exact.
        return string.Equals(origin.TrimEnd('/'), uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string[]> GetAllowedOriginsAsync(HttpContext context, bool includeClientOrigins)
    {
        var staticOnly = configuration.GetSection("AllowedCorsOrigins").Get<string[]>() ?? [];

        // Outside the protocol surface, only operator-controlled configuration counts. Resolved without
        // touching the client store or the cache, so a registrant cannot influence this at all.
        if (!includeClientOrigins)
        {
            return staticOnly
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var tenant = context.RequestServices.GetService<ITenantContext>();
        var cacheKey = CacheKeyFor(tenant);
        var arrived = Clock.GetTimestamp();

        if (_cache.TryGetValue(cacheKey, out var entry) && Clock.GetUtcNow() - entry.ReadAt < RefreshAge)
            return entry.Origins;

        var arrivalStamp = InvalidationStamp(cacheKey);
        var gate = _gates.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0))
        {
            // Another request is reading. An entry short of the maximum age is served rather than queued behind.
            if (_cache.TryGetValue(cacheKey, out entry) && Clock.GetUtcNow() - entry.ReadAt < MaxAge)
                return entry.Origins;

            await gate.WaitAsync();
        }
        try
        {
            // Double-check after acquiring the lock.
            if (_cache.TryGetValue(cacheKey, out entry) && Clock.GetUtcNow() - entry.ReadAt < RefreshAge)
                return entry.Origins;

            var stamp = InvalidationStamp(cacheKey);
            var readAt = Clock.GetUtcNow();

            var staticOrigins = staticOnly;

            // A read this request waited for, too old to cache, still answers it, unless an invalidation came
            // between the start of that read and the request's arrival.
            if (_uncachedReads.TryGetValue(cacheKey, out var uncached) && uncached.At >= arrived
                && arrivalStamp.Clears <= uncached.Stamp.Clears
                && arrivalStamp.Invalidations <= uncached.Stamp.Invalidations)
            {
                return uncached.Origins;
            }

            // A read that has just failed answers for this request too: see ScanRetryDelay. With no entry to serve
            // the answer is the static origins, which an invalidation does not change.
            var servable = entry.Origins is not null && Clock.GetUtcNow() - entry.ReadAt < MaxAge;
            if (_failedScans.TryGetValue(cacheKey, out var failed)
                && (servable
                    ? failed.Stamp == stamp && Clock.GetElapsedTime(failed.At) < ScanRetryDelay
                    : failed.At >= arrived))
            {
                return servable
                    ? entry.Origins!
                    : staticOrigins
                        .Where(o => !string.IsNullOrWhiteSpace(o))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
            }

            var clientOrigins = new List<string>();
            var scanned = false;
            try
            {
                // Resolve IClientStore from the request scope (supports multi-tenant)
                var clientStore = context.RequestServices.GetRequiredService<IClientStore>();
                using var timeout = new CancellationTokenSource(ScanTimeout);
                var clients = await clientStore.GetAllAsync(timeout.Token);
                scanned = true;
                foreach (var client in clients)
                {
                    // A disabled client contributes nothing. Its origins were pooled in regardless, so
                    // disabling a client left its origin able to make credentialed cross-origin calls
                    // to the protocol surface — the one thing an operator disabling it is trying to
                    // stop.
                    if (!client.Enabled) continue;

                    foreach (var origin in client.AllowedCorsOrigins)
                    {
                        // Only a well-formed scheme://host[:port] is honoured. An entry with a path,
                        // a wildcard or trailing junk either never matches (dead configuration that
                        // reads as though it works) or, in the wildcard case, is a request to widen
                        // the policy in a way this provider must not grant.
                        if (IsValidOrigin(origin))
                            clientOrigins.Add(origin);
                        else
                            logger.LogWarning("Ignoring malformed CORS origin {Origin} on client {ClientId}", origin, client.ClientId);
                    }
                }
            }
            catch (Exception ex)
            {
                _failedScans[cacheKey] = (Clock.GetTimestamp(), stamp);
                logger.LogError(ex, "Failed to load client CORS origins for {CacheKey}", cacheKey);
            }

            if (!scanned)
            {
                // A recent entry beats collapsing to static-origins-only: dropping every client origin
                // because one scan timed out turns a slow store into a CORS outage for every relying
                // party. The entry is not re-dated, so it is read again after ScanRetryDelay; and it is
                // served only up to MaxAge, so a store that stays unreadable does not keep a disabled client
                // allowed.
                if (entry.Origins is { Length: > 0 } && Clock.GetUtcNow() - entry.ReadAt < MaxAge
                    && InvalidationStamp(cacheKey) == stamp)
                {
                    logger.LogWarning("Serving stale CORS origins for {CacheKey} after a failed refresh", cacheKey);
                    return entry.Origins;
                }

                return staticOrigins
                    .Where(o => !string.IsNullOrWhiteSpace(o))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }

            _failedScans.TryRemove(cacheKey, out _);

            var origins = staticOrigins
                .Concat(clientOrigins)
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            lock (_invalidationLock)
            {
                // Invalidated while it was being read: it may predate the change, so it is not cached, and a request
                // arriving from now on reads again.
                if ((_clearCount, _invalidationCounts.GetValueOrDefault(cacheKey)) == stamp)
                {
                    _cache[cacheKey] = (origins, readAt);
                    _uncachedReads.TryRemove(cacheKey, out _);
                }
                else
                {
                    _uncachedReads[cacheKey] = (Clock.GetTimestamp(), stamp, origins);
                }
            }
            logger.LogDebug("CORS origins cache refreshed for {CacheKey} with {Count} origins", cacheKey, origins.Length);
            return origins;
        }
        finally
        {
            gate.Release();
        }
    }
}
