namespace Authagonal.Server.Services;

/// <summary>
/// Configuration for in-memory cache durations.
/// Bound from the "Cache" configuration section.
/// </summary>
public sealed class CacheOptions
{
    public int CorsCacheMinutes { get; set; } = 60;
    public int OidcDiscoveryCacheMinutes { get; set; } = 60;
    public int SamlMetadataCacheMinutes { get; set; } = 60;
    public int OidcStateLifetimeMinutes { get; set; } = 10;
    public int SamlReplayLifetimeMinutes { get; set; } = 10;
    public int HealthCheckTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// How long the /health probe's answer is reused before the storage backend is queried again.
    /// Matches the <c>Cache-Control: max-age</c> the endpoint advertises. Set to 0 to probe on every
    /// request — which re-opens the anonymous amplification the cache exists to close.
    /// </summary>
    public int HealthCheckCacheSeconds { get; set; } = 5;

    /// <summary>
    /// How long this process uses its snapshot of the organisations' sign-in rules and verified domains before
    /// it lists the organisations again (<see cref="SignInRuleSnapshots"/>). This process's own organisation
    /// writes drop the snapshot at once; another process's show within this many seconds. Set to 0 to list the
    /// organisations on every sign-in.
    /// </summary>
    public int SignInRulesCacheSeconds { get; set; } = 30;
}
