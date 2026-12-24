using System.Security.Cryptography;
using System.Text;
using Authagonal.Bff;
using Authagonal.Core.Clustering;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>A lease's name is kept, and logged, by its store, and the session id is the session cookie's value.</summary>
public sealed class BffLeaseNameTests
{
    private const string Id = "q3Jx0b7mTnYw5cVf8sKd2hLp9aZe4uRgXoCiB1yNtMs";

    [Fact]
    public async Task ARefreshAndASignOut_TakeALeaseNamedAfterAHashOfTheSessionId()
    {
        var options = Options.Create(new AuthagonalBffOptions
        {
            Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", RefreshThresholdSeconds = 60,
        });
        var store = new DistributedCacheBffSessionStore(
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var session = new BffSession
        {
            SessionId = Id, TenantKey = "t", Subject = "user-1", IdToken = "id-1", AccessToken = "access-1",
            RefreshToken = "refresh-1", AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(8), CreatedAt = DateTimeOffset.UtcNow,
        };
        await store.SetAsync(session);
        var leases = new Leases();
        var coordinator = new BffRefreshCoordinator(
            new Tokens(), store, new StaticBffTenantResolver(options), options,
            NullLogger<BffRefreshCoordinator>.Instance, leases);

        var refreshed = await coordinator.EnsureFreshAsync(session);
        await coordinator.EndSessionAsync(refreshed!, await new StaticBffTenantResolver(options).ResolveAsync("t"));

        var name = "bff-refresh:t:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Id))).ToLowerInvariant();
        Assert.Equal([name, name], leases.Names);
    }

    private sealed class Leases : ILeaseProvider
    {
        public List<string> Names { get; } = [];

        public Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default)
        {
            Names.Add(resource);
            return Task.FromResult(true);
        }

        public Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Tokens : ITokenClient
    {
        public Task<TokenResult> RefreshAsync(BffTenantConfig t, string refreshToken, CancellationToken ct = default) =>
            Task.FromResult(new TokenResult("access-2", "refresh-2", null, 3600));
        public Task RevokeAsync(BffTenantConfig t, string refreshToken, CancellationToken ct = default) => Task.CompletedTask;
        public Task<TokenResult> ExchangeCodeAsync(BffTenantConfig t, string c, string r, string v, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TokenResult> ExchangeTokenAsync(BffTenantConfig t, string s, IReadOnlyDictionary<string, string>? e = null, string? scope = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
