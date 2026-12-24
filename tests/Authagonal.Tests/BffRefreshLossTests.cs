using System.Collections.Concurrent;
using Authagonal.Bff;
using Authagonal.Core.Clustering;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A rotated refresh token must survive what happens between redeeming the old one and saving the new one: the
/// request being abandoned, the store failing, and another replica arriving while the token call is slow.
/// </summary>
public sealed class BffRefreshLossTests
{
    // ---- (a) lost rotation --------------------------------------------------------------------

    [Fact]
    public async Task RequestAbandonedDuringRedemption_NextRefreshMustNotPresentTheSpentToken()
    {
        var store = new Store();
        using var request = new CancellationTokenSource();
        var tokens = new SpendingTokenClient { OnFirstRedemption = request.Cancel };   // the browser goes away mid-call
        var replica = Coordinator(store, tokens, leases: null);
        var session = await SeedAsync(store);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replica.EnsureFreshAsync(session, request.Token));

        // Next request (fresh ct), session re-read from the shared store as the endpoints do.
        var again = await replica.EnsureFreshAsync((await store.GetAsync(session.SessionId))!);

        Assert.Equal(0, tokens.ReplayAttempts);                      // never presents the spent token
        Assert.NotNull(again);                                       // not signed out
        Assert.NotNull(await store.GetAsync(session.SessionId));     // session survives
    }

    [Fact]
    public async Task StoreWriteThrowsOnce_NextRefreshMustNotPresentTheSpentToken()
    {
        var store = new Store { ThrowOnNextSet = true };
        var tokens = new SpendingTokenClient();
        var replica = Coordinator(store, tokens, leases: null);
        var session = await SeedAsync(store);
        store.ThrowOnNextSet = true; // seeding consumed nothing, but be explicit

        Assert.Equal("access-2", (await replica.EnsureFreshAsync(session))?.AccessToken);   // the write is retried

        var again = await replica.EnsureFreshAsync((await store.GetAsync(session.SessionId))!);

        Assert.Equal(0, tokens.ReplayAttempts);
        Assert.NotNull(again);
        Assert.NotNull(await store.GetAsync(session.SessionId));
    }

    // ---- (b) lease shorter than the call ------------------------------------------------------

    [Fact]
    public async Task SlowTokenCall_SecondReplicaMustNotRedeemTheSameToken()
    {
        var clock = new ManualClock();
        var leases = new ClockedLeaseProvider(clock);
        var store = new Store();
        var tokens = new SpendingTokenClient { HoldEveryCall = true };
        var replicaA = Coordinator(store, tokens, leases);
        var replicaB = Coordinator(store, tokens, leases);
        var session = await SeedAsync(store);

        var first = replicaA.EnsureFreshAsync(session);
        await tokens.FirstEntered.Task;                 // A holds the lease, IdP is slow

        clock.Advance(TimeSpan.FromSeconds(16));         // longer than callers wait for a token call; A has not renewed
        var second = replicaB.EnsureFreshAsync(session);

        // Vulnerable: B takes the lapsed lease and reaches the token call within milliseconds.
        // Fixed: B keeps following (bounded by LeaseWait, 5 s real time) and never gets there.
        await Task.WhenAny(second, tokens.SecondEntered.Task);
        tokens.Release();
        var a = await first;
        var b = await second;

        Assert.Equal(1, tokens.Presentations);   // the token call was entered once, by A only
        Assert.Equal(1, tokens.Redemptions);
        Assert.Equal(0, tokens.ReplayAttempts);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.NotNull(await store.GetAsync(session.SessionId));
    }

    // -------------------------------------------------------------------------------------------

    private static BffRefreshCoordinator Coordinator(Store store, SpendingTokenClient tokens, ILeaseProvider? leases) =>
        new(tokens, store, new Tenants(),
            Options.Create(new AuthagonalBffOptions { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", RefreshThresholdSeconds = 60 }),
            NullLogger<BffRefreshCoordinator>.Instance, leases);

    private static async Task<BffSession> SeedAsync(Store store)
    {
        var s = new BffSession
        {
            SessionId = "session-1", Subject = "user-1", IdToken = "id-1", AccessToken = "access-1", RefreshToken = "refresh-1",
            AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(8), CreatedAt = DateTimeOffset.UtcNow,
        };
        await store.SetAsync(s);
        return s;
    }

    private sealed class ManualClock
    {
        private long _ticks;
        public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>Exclusive lease whose expiry is judged on a manual clock; renewal by the holder extends it.</summary>
    private sealed class ClockedLeaseProvider(ManualClock clock) : ILeaseProvider
    {
        private readonly object _l = new();
        private readonly Dictionary<string, (string Node, TimeSpan Expires)> _held = new();
        public List<TimeSpan> TtlsRequested { get; } = new();

        public Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default)
        {
            lock (_l)
            {
                TtlsRequested.Add(ttl);
                if (_held.TryGetValue(resource, out var h) && h.Expires > clock.Now && h.Node != nodeId)
                    return Task.FromResult(false);
                _held[resource] = (nodeId, clock.Now + ttl);
                return Task.FromResult(true);
            }
        }

        public Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default)
        {
            lock (_l)
                if (_held.TryGetValue(resource, out var h) && h.Node == nodeId) _held.Remove(resource);
            return Task.CompletedTask;
        }
    }

    private sealed class Store : IBffSessionStore
    {
        private readonly ConcurrentDictionary<string, BffSession> _s = new();
        public bool ThrowOnNextSet { get; set; }

        public Task<BffSession?> GetAsync(string id, CancellationToken ct = default)
            => Task.FromResult(_s.TryGetValue(id, out var s) ? Clone(s) : null);

        public Task SetAsync(BffSession session, CancellationToken ct = default)
        {
            if (ThrowOnNextSet && session.AccessToken != "access-1") // only the post-redemption write fails
            {
                ThrowOnNextSet = false;
                throw new InvalidOperationException("cache backend blipped");
            }
            _s[session.SessionId] = Clone(session);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string id, CancellationToken ct = default) { _s.TryRemove(id, out _); return Task.CompletedTask; }
        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);

        private static BffSession Clone(BffSession s) => new()
        {
            SessionId = s.SessionId, TenantKey = s.TenantKey, Sid = s.Sid, Subject = s.Subject, IdToken = s.IdToken,
            AccessToken = s.AccessToken, RefreshToken = s.RefreshToken, AccessTokenExpiresAt = s.AccessTokenExpiresAt,
            ExpiresAt = s.ExpiresAt, CreatedAt = s.CreatedAt, Claims = new Dictionary<string, string>(s.Claims),
        };
    }

    /// <summary>Strict-rotation IdP: a handle is spent on first presentation; presenting it again is replay.</summary>
    private sealed class SpendingTokenClient : ITokenClient
    {
        private readonly ConcurrentDictionary<string, byte> _spent = new();
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered, _redemptions, _replays, _issued = 1, _calls;

        public bool HoldEveryCall { get; init; }
        /// <summary>Run on the first call once the handle has been spent, before the answer is returned. The call
        /// then takes a moment more and honours the token it was given, as a real HTTP call does.</summary>
        public Action? OnFirstRedemption { get; init; }
        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Presentations => Volatile.Read(ref _entered);
        public int Redemptions => Volatile.Read(ref _redemptions);
        public int ReplayAttempts => Volatile.Read(ref _replays);
        public void Release() => _gate.TrySetResult();

        public async Task<TokenResult> RefreshAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _entered) == 1) FirstEntered.TrySetResult(); else SecondEntered.TrySetResult();
            if (HoldEveryCall) await _gate.Task;

            if (!_spent.TryAdd(refreshToken, 0))
            {
                Interlocked.Increment(ref _replays);
                throw new BffTokenException("invalid_grant (refresh token replay - grant family revoked)");
            }
            Interlocked.Increment(ref _redemptions);
            if (OnFirstRedemption is not null && Interlocked.Increment(ref _calls) == 1)
            {
                OnFirstRedemption();
                await Task.Delay(100, ct);
            }

            var n = Interlocked.Increment(ref _issued);
            return new TokenResult($"access-{n}", $"refresh-{n}", $"id-{n}", 3600);
        }

        public Task<TokenResult> ExchangeCodeAsync(BffTenantConfig t, string c, string r, string v, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RevokeAsync(BffTenantConfig t, string rt, CancellationToken ct = default) => Task.CompletedTask;
        public Task<TokenResult> ExchangeTokenAsync(BffTenantConfig t, string s, IReadOnlyDictionary<string, string>? e = null, string? scope = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Tenants : IBffTenantResolver
    {
        private static readonly BffTenantConfig T = new() { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", Scope = ["openid", "offline_access"] };
        public Task<BffTenantConfig?> ResolveAsync(string? k, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(T);
        public Task<BffTenantConfig?> ResolveByIssuerAsync(string i, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(T);
    }
}
