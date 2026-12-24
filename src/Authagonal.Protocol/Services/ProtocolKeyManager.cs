using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Protocol.Services;

/// <summary>
/// Protocol's implementation of <see cref="IKeyManager"/>. Ensures an active signing key exists
/// at startup and caches signing credentials in memory. Refreshes periodically to pick up
/// externally rotated keys, and again as the cached key reaches its expiry. No cluster awareness — suited
/// to embedded single-tenant hosts.
/// </summary>
public sealed class ProtocolKeyManager : IKeyManager, IHostedService, IDisposable
{
    /// <summary>How long before expiry the timer wakes, so a successor can still be published and cached.</summary>
    private static readonly TimeSpan ExpiryLead = TimeSpan.FromMinutes(1);

    /// <summary>A refresh that fails this close to expiry is retried on a backoff rather than the interval.</summary>
    private static readonly TimeSpan RetryWindow = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Under the longest delay <see cref="Timer"/> accepts.</summary>
    private static readonly TimeSpan MaxDelay = TimeSpan.FromDays(45);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ProtocolKeyManager> _logger;
    private readonly IOptionsMonitor<AuthagonalProtocolOptions> _options;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _timerGate = new();
    private Timer? _refreshTimer;
    private bool _stopped;
    private int _retries;

    /// <summary>What one refresh read, published by a single assignment so the signer and the JWKS can
    /// never come from different refreshes.</summary>
    /// <param name="Credentials">Null once the store no longer holds the key that was signing.</param>
    /// <param name="ExpiresAt">So a stale cache cannot keep signing with a retired key between refreshes.</param>
    /// <param name="Successor">The published key that takes over at <paramref name="ExpiresAt"/>, if any.</param>
    private sealed record KeySet(
        SigningCredentials? Credentials, DateTimeOffset ExpiresAt,
        SigningCredentials? Successor, DateTimeOffset SuccessorExpiresAt,
        IReadOnlyList<JsonWebKey> Jwks);

    private volatile KeySet? _keys;

    public ProtocolKeyManager(
        IServiceScopeFactory scopeFactory,
        ILogger<ProtocolKeyManager> logger,
        IOptionsMonitor<AuthagonalProtocolOptions> options)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _options = options;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await RefreshKeysAsync(cancellationToken);
        lock (_timerGate)
        {
            _stopped = false;
            _refreshTimer ??= new Timer(
                _ => _ = RefreshKeysInBackgroundAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        ScheduleNextRefresh(succeeded: true);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_timerGate)
        {
            _stopped = true;
            _refreshTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_timerGate)
        {
            _stopped = true;
            _refreshTimer?.Dispose();
            _refreshTimer = null;
        }

        _lock.Dispose();
    }

    /// <remarks>
    /// The expiry check is the point. This returned whatever was cached, and the cache refreshes only
    /// every <c>SigningKeyCacheRefreshMinutes</c> (60 by default) — so for up to an hour after a key
    /// expired, a node that had not yet refreshed kept MINTING tokens with a retired key, whose JWK
    /// every refreshed node had already stopped publishing. Those tokens were unverifiable by anyone
    /// from the moment they were issued. Worse, a key-store outage makes the background refresh
    /// swallow its exception, so the stale credentials would have been used indefinitely.
    /// <para>
    /// The successor cached at the last refresh takes over at the expiry instant without any I/O. It was
    /// published ahead, so it is already in this node's JWKS and in every peer's.
    /// </para>
    /// <para>
    /// Failing loudly is the right direction: refusing to mint is a visible outage, while minting
    /// with a retired key produces tokens that fail at every relying party for reasons none of them
    /// can diagnose.
    /// </para>
    /// </remarks>
    public SigningCredentials GetSigningCredentials()
    {
        var keys = _keys
            ?? throw new InvalidOperationException("Signing key has not been initialized. Ensure ProtocolKeyManager is started.");

        var now = DateTimeOffset.UtcNow;
        if (keys.Credentials is { } credentials && now < keys.ExpiresAt)
            return credentials;

        if (keys.Successor is { } successor && now < keys.SuccessorExpiresAt)
            return successor;

        if (keys.Credentials is null)
            throw new InvalidOperationException(
                "The signing key this node was using is no longer in the store and no published successor can " +
                "take over. A refresh is due.");

        throw new InvalidOperationException(
            $"The cached signing key '{keys.Credentials.Key.KeyId}' expired at {keys.ExpiresAt:O}. Refusing to " +
            "sign with a retired key — tokens minted under it are no longer verifiable. A refresh " +
            "is due; if this persists the signing-key store is unreachable.");
    }

    public IReadOnlyList<JsonWebKey> GetSecurityKeys() => _keys?.Jwks ?? [];

    public Task ForceRefreshAsync(CancellationToken ct = default) => RefreshKeysAsync(ct);

    private void ScheduleNextRefresh(bool succeeded)
    {
        lock (_timerGate)
        {
            if (_stopped || _refreshTimer is null)
                return;

            _refreshTimer.Change(NextRefreshDelay(succeeded), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The periodic interval, cut short so that a refresh runs as the cached key expires.</summary>
    private TimeSpan NextRefreshDelay(bool succeeded)
    {
        var remaining = _keys!.ExpiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || (!succeeded && remaining <= RetryWindow))
        {
            var backoff = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(_retries++, 5)));
            return backoff < MaxRetryDelay ? backoff : MaxRetryDelay;
        }

        _retries = 0;
        int minutes;
        try
        {
            minutes = _options.CurrentValue.SigningKeyCacheRefreshMinutes;
        }
        catch (Exception ex)
        {
            // A reload can leave the options unbindable until they are corrected, and the timer is one-shot.
            _logger.LogError(ex, "The signing key options cannot be read; refreshing again in {Delay}", MaxRetryDelay);
            return MaxRetryDelay;
        }

        var delay = minutes > 0 ? TimeSpan.FromMinutes(minutes) : MaxDelay;
        var untilExpiry = remaining > ExpiryLead ? remaining - ExpiryLead : remaining + MinDelay;
        if (untilExpiry < delay)
            delay = untilExpiry;

        return delay < MinDelay ? MinDelay : delay > MaxDelay ? MaxDelay : delay;
    }

    private async Task RefreshKeysInBackgroundAsync()
    {
        if (_stopped)
            return;

        try { await RefreshKeysAsync(CancellationToken.None); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to refresh signing keys in background"); }
    }

    private async Task RefreshKeysAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        var succeeded = false;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var keyStore = scope.ServiceProvider.GetRequiredService<ISigningKeyStore>();

            try
            {
                await ReadAndCacheKeysAsync(scope.ServiceProvider, keyStore, ct);
                succeeded = true;
            }
            catch (Exception) when (!ct.IsCancellationRequested && _keys is not null)
            {
                // The cached set stays in use while a refresh cannot complete, but not the keys the store no
                // longer holds.
                await DropWithdrawnKeysAsync(keyStore, ct);
                throw;
            }
        }
        finally
        {
            // Scheduled inside the lock, so an earlier refresh cannot overwrite what a later one scheduled.
            try
            {
                if (succeeded || !ct.IsCancellationRequested)
                    ScheduleNextRefresh(succeeded);
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    private async Task ReadAndCacheKeysAsync(IServiceProvider services, ISigningKeyStore keyStore, CancellationToken ct)
    {
        var lifetimeDays = _options.CurrentValue.SigningKeyLifetimeDays;
        var rotationLeadTimeDays = _options.CurrentValue.KeyRotationLeadTimeDays;
        // The lease and node identity are optional — a host without clustering registers neither,
        // and a single node cannot race itself.
        var lease = services.GetService<Authagonal.Core.Clustering.ILeaseProvider>();
        var nodeId = services.GetService<Authagonal.Core.Clustering.ILeaderElection>()?.NodeId;

        var activeKey = await ProtocolSigningKeyOps.EnsureActiveKeyAsync(
            keyStore, lifetimeDays, _logger, ct, lease, nodeId, rotationLeadTimeDays);

        // Publish the NEXT key before it is needed, so no verifier meets it for the first time inside a
        // token. Runs after the active key is settled and before the JWKS document is rebuilt below, so a
        // successor published on this pass is advertised on this pass.
        try
        {
            await ProtocolSigningKeyOps.PublishSuccessorIfDueAsync(
                keyStore, lifetimeDays, _logger, ct, lease, nodeId, rotationLeadTimeDays);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // A readable active key can sign whether or not its successor could be written just now.
            _logger.LogError(ex, "Publishing the successor signing key failed; it is retried at the next refresh");
        }

        var stored = await keyStore.GetAllAsync(ct);
        var jwks = ProtocolSigningKeyOps.BuildJwks(stored, _logger, _keys?.Jwks);
        if (jwks.All(k => k.Kid != activeKey.KeyId))
            jwks.Add(ProtocolSigningKeyOps.BuildJwk(activeKey));

        var now = DateTimeOffset.UtcNow;
        var successor = ProtocolSigningKeyOps.FindSuccessor(
            stored, activeKey.ExpiresAt > now ? activeKey.ExpiresAt : now, lifetimeDays, rotationLeadTimeDays);

        _keys = new KeySet(
            ProtocolSigningKeyOps.BuildSigningCredentials(activeKey), activeKey.ExpiresAt,
            successor is null ? null : ProtocolSigningKeyOps.BuildSigningCredentials(successor),
            successor?.ExpiresAt ?? default, jwks);

        _logger.LogInformation(
            "Signing keys refreshed. Active key: {KeyId}, Total valid keys in JWKS: {Count}",
            activeKey.KeyId, jwks.Count);
    }

    /// <summary>
    /// Takes out of the cached set what the store has withdrawn: a key whose row is gone stops signing and is no
    /// longer published, and a deactivated key stops signing and stays published. A store that cannot be listed
    /// leaves the set as it was.
    /// </summary>
    private async Task DropWithdrawnKeysAsync(ISigningKeyStore keyStore, CancellationToken ct)
    {
        var held = _keys!;
        IReadOnlyList<SigningKeyInfo> stored;
        try
        {
            stored = await keyStore.GetAllAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The signing keys cannot be listed; the cached set stays in use");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var listed = stored.Select(k => k.KeyId).ToHashSet(StringComparer.Ordinal);
        var signer = held.Credentials is { } cached && stored.Any(k => k.KeyId == cached.Key.KeyId && k.IsActive)
            ? cached
            : null;

        // The successor takes over by the rule a starting node follows: not while another key is active and
        // unexpired, whether or not it can be read.
        var successor = held.Successor;
        if (successor is not null)
        {
            var row = stored.FirstOrDefault(k => k.KeyId == successor.Key.KeyId);
            if (row is null
                || (!row.IsActive && (row.Deactivated
                                      || (signer is null && stored.Any(k => k.IsActive && k.ExpiresAt > now)))))
            {
                successor = null;
            }
        }

        var jwks = held.Jwks.Where(k => listed.Contains(k.Kid)).ToList();

        if (signer == held.Credentials && successor == held.Successor && jwks.Count == held.Jwks.Count)
            return;

        _keys = new KeySet(
            signer, signer is null ? DateTimeOffset.MinValue : held.ExpiresAt,
            successor, successor is null ? default : held.SuccessorExpiresAt, jwks);

        _logger.LogWarning(
            "Signing keys removed or deactivated in the store are no longer used: {Count} key(s) remain in the JWKS, and the "
            + "cached signing key {SignerState}",
            jwks.Count,
            signer is not null ? "is unchanged" : successor is not null ? "gives way to its successor" : "no longer signs");
    }
}
