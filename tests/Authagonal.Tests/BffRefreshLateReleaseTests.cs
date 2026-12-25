using System.Collections.Concurrent;
using Authagonal.Bff;
using Authagonal.Core.Clustering;
using Authagonal.SqlProvider.Clustering;
using Authagonal.SqlProvider.Sql;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>A refresh stops waiting for a slow lease release, so the release can land while this instance's next
/// refresh of the session holds the lease.</summary>
public sealed class BffRefreshLateReleaseTests
{
    private const string Id = "q3Jx0b7mTnYw5cVf8sKd2hLp9aZe4uRgXoCiB1yNtMs";

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task ALeaseReleaseThatLandsLate_DoesNotFreeTheNextRefreshsLease(string backend)
    {
        await using var database = SqlTestSource.Sqlite();
        await database.EnsureTableAsync("ClusterLeases");
        var leases = new LateRelease(backend == "sqlite"
            ? new SqlLeaseProvider(new SqlTable(database, "ClusterLeases"), NullLogger<SqlLeaseProvider>.Instance)
            : new ExclusiveLeases());
        var store = new Store();
        var session = new BffSession
        {
            SessionId = Id, Subject = "user-1", IdToken = "id-1", AccessToken = "access-1", RefreshToken = "refresh-1",
            AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(8), CreatedAt = DateTimeOffset.UtcNow,
        };
        await store.SetAsync(session);
        var tokens = new Tokens();
        var here = Coordinator(store, tokens, leases);
        var elsewhere = Coordinator(store, tokens, leases);

        // Answered 503, and the release does not return in time.
        await here.EnsureFreshAsync(session);
        await Task.Delay(TimeSpan.FromSeconds(2.5)); // past the 5 seconds before the session's next attempt

        var answered = leases.Answered;
        var second = here.EnsureFreshAsync(session);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (leases.Answered == answered)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the lease was not asked for");
            await Task.Delay(20);
        }
        await leases.LandAsync();
        await tokens.SecondEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await elsewhere.EnsureFreshAsync(session);

        Assert.Equal(["refresh-1", "refresh-1"], tokens.Presented);
        tokens.Answer.SetResult();
        Assert.Equal("access-2", (await second)!.AccessToken);
        Assert.Equal(3, leases.Holders.Distinct().Count()); // one for each refresh that asked
        Assert.All(leases.Holders, holder => Assert.DoesNotContain(Id, holder, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASignOutsLeaseReleaseThatLandsLate_DoesNotFreeTheNextSignOutsLease()
    {
        var provider = new ExclusiveLeases();
        var leases = new LateRelease(provider);
        var store = new Store();
        var session = new BffSession
        {
            SessionId = Id, Subject = "user-1", IdToken = "id-1", AccessToken = "access-1",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(8), CreatedAt = DateTimeOffset.UtcNow,
        };
        var here = Coordinator(store, new Tokens(), leases);
        await here.EndSessionAsync(session, null); // its release does not return in time

        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Reading = async () =>
        {
            reading.TrySetResult();
            await resume.Task;
        };
        var answered = leases.Answered;
        var second = here.EndSessionAsync(session, null);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (leases.Answered == answered)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the lease was not asked for");
            await Task.Delay(20);
        }
        await leases.LandAsync();
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(await provider.TryAcquireOrRenewAsync(leases.Resource!, "another instance", TimeSpan.FromSeconds(30)));
        resume.SetResult();
        await second;
        Assert.All(leases.Holders, holder => Assert.DoesNotContain(Id, holder, StringComparison.Ordinal));
    }

    private static BffRefreshCoordinator Coordinator(Store store, Tokens tokens, ILeaseProvider leases) =>
        new(tokens, store, new Resolver(), Options.Create(new AuthagonalBffOptions
        {
            Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", RefreshThresholdSeconds = 60,
        }), NullLogger<BffRefreshCoordinator>.Instance, leases);

    /// <summary>The first release reaches the provider only at <see cref="LandAsync"/>.</summary>
    private sealed class LateRelease(ILeaseProvider inner) : ILeaseProvider
    {
        private readonly TaskCompletionSource _land = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _late = Task.CompletedTask;
        private int _releases;
        private int _answered;

        public ConcurrentQueue<string> Holders { get; } = new();
        public string? Resource { get; private set; }
        public int Answered => Volatile.Read(ref _answered);

        public async Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default)
        {
            Holders.Enqueue(nodeId);
            Resource = resource;
            var taken = await inner.TryAcquireOrRenewAsync(resource, nodeId, ttl, ct);
            Interlocked.Increment(ref _answered);
            return taken;
        }

        public Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _releases) > 1)
                return inner.ReleaseAsync(resource, nodeId, ct);

            return _late = LateAsync();

            async Task LateAsync()
            {
                await _land.Task;
                await inner.ReleaseAsync(resource, nodeId, CancellationToken.None);
            }
        }

        public Task LandAsync()
        {
            _land.SetResult();
            return _late;
        }
    }

    private sealed class ExclusiveLeases : ILeaseProvider
    {
        private readonly ConcurrentDictionary<string, string> _held = new();

        public Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default) =>
            Task.FromResult(_held.GetOrAdd(resource, nodeId) == nodeId);

        public Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default)
        {
            _held.TryRemove(new KeyValuePair<string, string>(resource, nodeId));
            return Task.CompletedTask;
        }
    }

    /// <summary>The first redemption is answered 503; the second waits for <see cref="Answer"/>.</summary>
    private sealed class Tokens : ITokenClient
    {
        public ConcurrentQueue<string> Presented { get; } = new();
        public TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<TokenResult> RefreshAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default)
        {
            Presented.Enqueue(refreshToken);
            var call = Presented.Count;
            if (call == 1)
                throw new BffTokenException("unavailable", 503, null);
            if (call == 2)
            {
                SecondEntered.SetResult();
                await Answer.Task;
            }
            return new TokenResult("access-2", "refresh-2", null, 3600);
        }

        public Task RevokeAsync(BffTenantConfig t, string refreshToken, CancellationToken ct = default) => Task.CompletedTask;
        public Task<TokenResult> ExchangeCodeAsync(BffTenantConfig t, string c, string r, string v, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TokenResult> ExchangeTokenAsync(BffTenantConfig t, string s, IReadOnlyDictionary<string, string>? e = null, string? scope = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Store : IBffSessionStore
    {
        private volatile BffSession? _session;

        public Func<Task>? Reading { get; set; }

        public async Task<BffSession?> GetAsync(string id, CancellationToken ct = default)
        {
            if (Reading is { } reading)
                await reading();
            return _session;
        }
        public Task SetAsync(BffSession session, CancellationToken ct = default) { _session = session; return Task.CompletedTask; }
        public Task RemoveAsync(string id, CancellationToken ct = default) { _session = null; return Task.CompletedTask; }
        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class Resolver : IBffTenantResolver
    {
        private static readonly BffTenantConfig Tenant =
            new() { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };

        public Task<BffTenantConfig?> ResolveAsync(string? tenantKey, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(Tenant);
        public Task<BffTenantConfig?> ResolveByIssuerAsync(string issuer, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(Tenant);
    }
}
