using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Authagonal.Bff;
using Authagonal.Core.Clustering;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>The session id is the session cookie's value, so no log record may carry it: not in its message, its
/// structured values or its exception. The fakes' errors name the key they were given, as a store's can.</summary>
public sealed class BffLogSessionIdTests
{
    private const string Id = "q3Jx0b7mTnYw5cVf8sKd2hLp9aZe4uRgXoCiB1yNtMs";

    private static readonly string Ref = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Id)))[..12].ToLowerInvariant();

    [Fact]
    public async Task NoLogRecord_CarriesTheSessionId()
    {
        var log = new Records();

        // A refresh that succeeds, one the token endpoint rejects, and one it cannot answer.
        await RefreshAsync(log, new Store(), new Tokens());
        await RefreshAsync(log, new Store(), new Tokens { Refresh = () => throw new BffTokenException("no", 400, "invalid_grant") });
        await RefreshAsync(log, new Store(), new Tokens { Refresh = () => throw new HttpRequestException("token endpoint down") });

        // The store will not take the redeemed session.
        await RefreshAsync(log, new Store { FailWrites = true }, new Tokens());

        // Sign-out with the provider down and the store's lock failing to be taken, then to be released.
        var down = new Tokens { Revoke = () => throw new HttpRequestException("revocation endpoint down") };
        await SignOutAsync(log, new LockingStore { FailAcquire = true }, down);
        await SignOutAsync(log, new LockingStore { FailRelease = true }, down);
        await SignOutAsync(log, new Store(), down, new Leases { FailRelease = true });

        // The rest of what a refresh can report.
        await RefreshAsync(log, new Store(), new Tokens(), resolver: new Resolver(null));
        await RefreshAsync(log, new Store(), new Tokens(), reader: new Reader(() => Token("someone-else")));
        await RefreshAsync(log, new Store(), new Tokens(), reader: new Reader(() => throw new HttpRequestException("keys down")));
        await RefreshAsync(log, new Store(), new Tokens(), new Leases { Held = true });
        await RefreshAsync(log, new LockingStore { Delay = TimeSpan.FromSeconds(3) }, new Tokens()); // the lock runs short

        // A token exchange whose result the cache will not take, and one that is refused.
        await ExchangeAsync(log, new Tokens(), new FailingCache());
        await ExchangeAsync(log, new Tokens { Exchange = () => throw new BffTokenException("no", 400, "invalid_target") },
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));

        var leaks = log.All.Where(r => r.Everything.Contains(Id, StringComparison.Ordinal)).Select(r => r.Template).Distinct().ToList();
        Assert.True(leaks.Count == 0, $"{leaks.Count} kinds of log record carry the session id:\n{string.Join('\n', leaks)}");

        var aboutASession = log.All.Where(r => r.Template.Contains("{SessionRef}", StringComparison.Ordinal)).ToList();
        Assert.All(aboutASession, r => Assert.Equal(Ref, r.State["SessionRef"]));
        Assert.Equal(13, aboutASession.Select(r => r.Template).Distinct().Count()); // every such line was reached

        // An error that named the session is still there to read, under the reference.
        Assert.Contains(log.All, r => r.Exception?.Contains($"agbff:sess:{Ref}", StringComparison.Ordinal) == true);
    }

    private static BffSession Session() => new()
    {
        SessionId = Id, TenantKey = "t", Subject = "user-1", IdToken = "id-1", AccessToken = "access-1", RefreshToken = "refresh-1",
        AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(8), CreatedAt = DateTimeOffset.UtcNow,
    };

    private static BffTenantConfig Tenant { get; } =
        new() { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };

    private static BffRefreshCoordinator Coordinator(
        Records log, Store store, Tokens tokens, ILeaseProvider? leases = null, Reader? reader = null, Resolver? resolver = null) =>
        new(tokens, store, resolver ?? new Resolver(Tenant),
            Options.Create(new AuthagonalBffOptions
            {
                Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", RefreshThresholdSeconds = 60,
            }),
            log.For<BffRefreshCoordinator>(), leases, reader);

    private static async Task RefreshAsync(
        Records log, Store store, Tokens tokens, ILeaseProvider? leases = null, Reader? reader = null, Resolver? resolver = null)
    {
        var session = Session();
        store.Seed(session);
        await Coordinator(log, store, tokens, leases, reader, resolver).EnsureFreshAsync(session);
    }

    private static async Task SignOutAsync(Records log, Store store, Tokens tokens, ILeaseProvider? leases = null)
    {
        var session = Session();
        store.Seed(session);
        await Coordinator(log, store, tokens, leases).EndSessionAsync(session, Tenant);
    }

    private static Task ExchangeAsync(Records log, Tokens tokens, IDistributedCache cache) =>
        new BffExchangedTokens(tokens, new Resolver(Tenant), cache, log.For<BffExchangedTokens>())
            .GetOrExchangeAsync(Session(), "access-1", new Dictionary<string, string> { ["project_id"] = "p" }, default);

    private static JsonWebToken Token(string subject) => new(
        $"{Base64("""{"alg":"none"}""")}.{Base64($$"""{"sub":"{{subject}}"}""")}.");

    private static string Base64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record Record(string Template, IReadOnlyDictionary<string, object?> State, string? Exception, string Everything);

    private sealed class Records
    {
        private readonly ConcurrentQueue<Record> _all = new();
        public IReadOnlyCollection<Record> All => _all;
        public ILogger<T> For<T>() => new Logger<T>(this);

        private sealed class Logger<T>(Records records) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var values = ((IReadOnlyList<KeyValuePair<string, object?>>)state!).ToDictionary(kv => kv.Key, kv => kv.Value);
                var everything = string.Join('\n', [formatter(state, exception), .. values.Values.Select(v => $"{v}"), $"{exception}"]);
                records._all.Enqueue(new((string)values["{OriginalFormat}"]!, values, exception?.ToString(), everything));
            }
        }
    }

    private class Store : IBffSessionStore
    {
        private BffSession? _session;
        public bool FailWrites { get; init; }
        public TimeSpan Delay { get; init; }
        public void Seed(BffSession session) => _session = session;

        public async Task<BffSession?> GetAsync(string id, CancellationToken ct = default)
        {
            await Task.Delay(Delay, ct);
            return _session;
        }

        public Task SetAsync(BffSession session, CancellationToken ct = default)
        {
            if (FailWrites) throw new InvalidOperationException($"SET agbff:sess:{session.SessionId} timed out");
            _session = session;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string id, CancellationToken ct = default) { _session = null; return Task.CompletedTask; }
        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class LockingStore : Store, IBffRefreshLockStore
    {
        public bool FailAcquire { get; init; }
        public bool FailRelease { get; init; }

        public async Task<bool> TryAcquireRefreshLockAsync(string sessionId, TimeSpan ttl, CancellationToken ct = default)
        {
            await Task.Delay(Delay, ct);
            return FailAcquire ? throw new InvalidOperationException($"SET agbff:lock:{sessionId} failed") : true;
        }

        public Task ReleaseRefreshLockAsync(string sessionId, CancellationToken ct = default) =>
            FailRelease ? throw new InvalidOperationException($"DEL agbff:lock:{sessionId} failed") : Task.CompletedTask;
    }

    private sealed class Leases : ILeaseProvider
    {
        /// <summary>Another instance holds every lease.</summary>
        public bool Held { get; init; }
        public bool FailRelease { get; init; }

        public Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default) =>
            Task.FromResult(!Held);

        public Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default) =>
            FailRelease ? throw new InvalidOperationException($"lease {resource} could not be released") : Task.CompletedTask;
    }

    private sealed class Tokens : ITokenClient
    {
        public Func<TokenResult> Refresh { get; init; } = () => new("access-2", "refresh-2", "id-2", 3600);
        public Func<TokenResult> Exchange { get; init; } = () => new("exchanged", null, null, 3600);
        public Action Revoke { get; init; } = () => { };

        public Task<TokenResult> RefreshAsync(BffTenantConfig t, string refreshToken, CancellationToken ct = default) =>
            Task.FromResult(Refresh());
        public Task<TokenResult> ExchangeTokenAsync(BffTenantConfig t, string s, IReadOnlyDictionary<string, string>? e = null, string? scope = null, CancellationToken ct = default) =>
            Task.FromResult(Exchange());
        public Task RevokeAsync(BffTenantConfig t, string refreshToken, CancellationToken ct = default)
        {
            Revoke();
            return Task.CompletedTask;
        }
        public Task<TokenResult> ExchangeCodeAsync(BffTenantConfig t, string c, string r, string v, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FailingCache : IDistributedCache
    {
        public byte[]? Get(string key) => null;
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult<byte[]?>(null);
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw new IOException($"SET {key} timed out");
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => throw new IOException($"SET {key} timed out");
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) { }
        public Task RemoveAsync(string key, CancellationToken token = default) => Task.CompletedTask;
    }

    private sealed class Resolver(BffTenantConfig? tenant) : IBffTenantResolver
    {
        public Task<BffTenantConfig?> ResolveAsync(string? tenantKey, CancellationToken ct = default) => Task.FromResult(tenant);
        public Task<BffTenantConfig?> ResolveByIssuerAsync(string issuer, CancellationToken ct = default) => Task.FromResult(tenant);
    }

    private sealed class Reader(Func<JsonWebToken?> read) : IBffIdTokenReader
    {
        public Task<JsonWebToken?> TryReadAsync(BffTenantConfig tenant, string idToken, CancellationToken ct = default) =>
            Task.FromResult(read());
    }
}
