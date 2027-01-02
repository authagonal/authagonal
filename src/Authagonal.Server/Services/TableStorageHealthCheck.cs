using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services;

/// <summary>
/// Liveness probe for the storage backend: reads the signing keys, which exercises the same
/// path every token mint depends on.
/// </summary>
/// <remarks>
/// The answer is cached for <see cref="CacheOptions.HealthCheckCacheSeconds"/>. <c>/health</c> is
/// anonymous and deliberately unthrottled — an orchestrator's probes must never be refused — so
/// without a cache every unauthenticated request bought a live store query AND an
/// <see cref="Core.Services.IFieldCipher"/> unwrap of each private signing key, on every replica: a
/// one-line request amplified into database load, repeatable as fast as the caller can send it. The
/// <c>Cache-Control</c> header on the endpoint does not bound this — it is advice to intermediaries,
/// and a caller that ignores it (curl in a loop) reaches the check every time. Liveness does not
/// change faster than the window, so the cached answer is as true as a fresh one.
/// </remarks>
public sealed class TableStorageHealthCheck(ISigningKeyStore signingKeyStore, IOptions<CacheOptions> cacheOptions) : IHealthCheck
{
    private readonly object _gate = new();
    private HealthCheckResult _cached;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var window = TimeSpan.FromSeconds(cacheOptions.Value.HealthCheckCacheSeconds);
        var now = DateTimeOffset.UtcNow;

        lock (_gate)
        {
            if (window > TimeSpan.Zero && now - _cachedAt < window)
                return _cached;
        }

        var result = await ProbeAsync(cancellationToken);

        lock (_gate)
        {
            _cached = result;
            _cachedAt = now;
        }

        return result;
    }

    private async Task<HealthCheckResult> ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(cacheOptions.Value.HealthCheckTimeoutSeconds));

            // All of them: which active key a store hands out first says nothing about the others.
            var keys = await signingKeyStore.GetAllAsync(cts.Token);
            var unreadable = keys.Where(k => k.IsActive && k.ReadError is not null).ToList();
            var now = DateTimeOffset.UtcNow;

            // The exception stays out of the result: /health is anonymous and a host may write results out.
            if (unreadable.Count > 0)
            {
                if (!keys.Any(k => k.IsActive && ProtocolSigningKeyOps.CanSign(k, now)))
                    return HealthCheckResult.Unhealthy("The active signing key cannot be read");

                // Signing falls back to another active key, and every node reads the same rows: failing here
                // would take out all of them while they sign. An expired key no longer signs, so it is not named.
                var ids = unreadable.Where(k => k.ExpiresAt > now).Select(k => k.KeyId).Order(StringComparer.Ordinal).ToList();
                if (ids.Count > 0)
                    return HealthCheckResult.Degraded(
                        $"Signing key {string.Join(", ", ids)} cannot be read; another active key signs");
            }

            return HealthCheckResult.Healthy("Table Storage is accessible");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Table Storage is not accessible", ex);
        }
    }
}
