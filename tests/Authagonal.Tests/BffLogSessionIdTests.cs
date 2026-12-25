using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Authagonal.Bff;
using Authagonal.Core.Clustering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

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

        // Sign-out with the session store failing, where the endpoint reads it and where it is removed.
        await Assert.ThrowsAnyAsync<Exception>(() => LogoutAsync(log, new Store { FailReads = true }));
        await Assert.ThrowsAnyAsync<Exception>(() => SignOutAsync(log, new Store { FailRemovals = true }, new Tokens()));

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
        Assert.Equal(15, aboutASession.Select(r => r.Template).Distinct().Count()); // every such line was reached

        // An error that named the session is still there to read, under the reference.
        Assert.Contains(log.All, r => r.Exception?.Contains($"agbff:sess:{Ref}", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("the endpoint's read")]
    [InlineData("the sign-out's read")]
    [InlineData("the removal")]
    public async Task AStoreErrorAtSignOut_LeavesWithTheReferenceInPlaceOfTheSessionId(string failing)
    {
        var log = new Records();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => failing switch
        {
            "the endpoint's read" => LogoutAsync(log, new Store { FailReads = true }),
            "the sign-out's read" => SignOutAsync(log, new Store { FailReads = true }, new Tokens()),
            _ => SignOutAsync(log, new Store { FailRemovals = true }, new Tokens()),
        });

        Assert.DoesNotContain(Id, error.ToString(), StringComparison.Ordinal);
        Assert.Contains($"agbff:sess:{Ref}", error.ToString(), StringComparison.Ordinal);
        var line = Assert.Single(log.All, r => r.Template.StartsWith("BFF logout:", StringComparison.Ordinal));
        Assert.Equal(Ref, line.State["SessionRef"]);
        Assert.DoesNotContain(Id, line.Everything, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("proxy")]
    [InlineData("token")]
    [InlineData("ws-ticket")]
    public async Task AStoreErrorInARequest_LeavesWithTheReferenceInPlaceOfTheSessionId(string endpoint)
    {
        var log = new Records();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RequestAsync(log, new Store { FailReads = true }, endpoint));

        AssertNamedByReference(error);
        Assert.Empty(log.All); // the library adds no line of its own
    }

    [Theory]
    [InlineData("the refresh's read")]
    [InlineData("the read while another holds the lock")]
    [InlineData("the lock")]
    [InlineData("the lease")]
    public async Task AStoreErrorInARefresh_LeavesWithTheReferenceInPlaceOfTheSessionId(string failing)
    {
        var log = new Records();
        var session = Session();
        Store store = failing switch
        {
            "the refresh's read" => new Store { FailReads = true },
            "the read while another holds the lock" => new LockingStore { FailReads = true, Held = true },
            "the lock" => new LockingStore { FailAcquire = true },
            _ => new Store(),
        };
        store.Seed(session);
        var leases = failing == "the lease" ? new Leases { FailAcquire = true } : null;

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Coordinator(log, store, new Tokens(), leases).EnsureFreshAsync(session));

        Assert.DoesNotContain(Id, error.ToString(), StringComparison.Ordinal);
        Assert.Contains(Ref, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoreErrorThatDoesNotNameTheSession_IsThrownAsItCame()
    {
        var thrown = new InvalidOperationException("store down");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RequestAsync(new Records(), new Store { ReadError = thrown }, "user"));

        Assert.Same(thrown, error);
    }

    [Fact]
    public async Task ACancelledStoreCall_IsThrownAsItCame()
    {
        var thrown = new OperationCanceledException("the read was cancelled");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RequestAsync(new Records(), new Store { ReadError = thrown }, "user"));

        Assert.Same(thrown, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledStoreCallThatNamesTheSession_StaysACancellationAndNamesTheReference(bool task)
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var text = $"GET agbff:sess:{Id} was cancelled";
        OperationCanceledException thrown = task
            ? new TaskCanceledException(text, null, cancel.Token)
            : new OperationCanceledException(text, cancel.Token);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RequestAsync(new Records(), new Store { ReadError = thrown }, "user"));

        Assert.IsType(thrown.GetType(), error);
        Assert.Equal(cancel.Token, error.CancellationToken);
        AssertNamedByReference(error);
    }

    [Theory]
    [InlineData("Data")]
    [InlineData("the key of a Data entry")]
    [InlineData("an inner exception")]
    [InlineData("the Data of an inner exception")]
    public async Task AStoreErrorThatNamesTheSessionOnlyBesideItsText_IsReplaced(string where)
    {
        var key = $"agbff:sess:{Id}";
        Exception thrown = where switch
        {
            "Data" => new InvalidOperationException("store down") { Data = { ["args"] = new object[] { "GET", key } } },
            "the key of a Data entry" => new InvalidOperationException("store down") { Data = { [key] = 1 } },
            "an inner exception" => new QuietException(new InvalidOperationException($"GET {key} timed out")),
            _ => new InvalidOperationException("store down", new IOException("reset") { Data = { ["key"] = Encoding.UTF8.GetBytes(key) } }),
        };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RequestAsync(new Records(), new Store { ReadError = thrown }, "user"));

        Assert.NotSame(thrown, error);
        Assert.DoesNotContain(Id, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.Data);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("e", false)]
    [InlineData("123456789012345", false)]
    [InlineData("1234567890123456", true)]
    public void OnlyAnIdOfSixteenCharactersOrMore_IsReplaced(string sessionId, bool replaced)
    {
        var thrown = new InvalidOperationException($"the store timed out on {sessionId}");

        var error = BffSessionRef.Scrub(thrown, sessionId);

        Assert.Equal(replaced, !ReferenceEquals(thrown, error));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("write")]
    public async Task ACacheErrorAtTheExchange_LeavesWithTheReferenceInPlaceOfTheSessionId(string failing)
    {
        var cache = failing == "read"
            ? new FailingCache { ReadFails = true }
            : new FailingCache { WriteError = key => new InvalidOperationException($"SET {key} refused") };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => ExchangeAsync(new Records(), new Tokens(), cache));

        Assert.DoesNotContain(Id, error.ToString(), StringComparison.Ordinal);
        Assert.Contains($"agbff:xt:{Ref}:", error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>The id of a session a back-channel logout meets, which no cookie on the request names.</summary>
    private const string OtherId = "Zt5Lm8QwE2rY7uIoP4aSdF6gHjK1lZxC9vBnM3qWeRt";

    [Theory]
    [InlineData("sid")]
    [InlineData("sub")]
    public async Task AStoreErrorAtBackChannelLogout_PassesNothingOfItsTextOn(string claim)
    {
        var thrown = new TimeoutException($"DEL agbff:sess:{OtherId} timed out", new IOException(OtherId)) { Data = { ["key"] = OtherId } };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => BackChannelLogoutAsync(new Store { RemovalByClaimError = thrown }, claim));

        Assert.DoesNotContain(OtherId, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.Data);
        Assert.Null(error.InnerException);
        Assert.Contains("TimeoutException", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledBackChannelLogout_StaysACancellation()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var thrown = new TaskCanceledException($"DEL agbff:sess:{OtherId} was cancelled", null, cancel.Token);

        var error = await Assert.ThrowsAsync<TaskCanceledException>(
            () => BackChannelLogoutAsync(new Store { RemovalByClaimError = thrown }, "sid"));

        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.DoesNotContain(OtherId, error.ToString(), StringComparison.Ordinal);
    }

    private static async Task BackChannelLogoutAsync(Store store, string claim)
    {
        using var rsa = RSA.Create(2048);
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "k1" });
        var logoutToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://idp.example",
            Audience = "bff",
            Claims = new Dictionary<string, object>
            {
                [claim] = "s-1",
                ["events"] = new Dictionary<string, object>
                {
                    ["http://schemas.openid.net/event/backchannel-logout"] = new Dictionary<string, object>(),
                },
            },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
        var oidc = new BffOidcConfig(null, new HttpClient(new Discovery(
            $$"""{"keys":[{"kty":"RSA","use":"sig","kid":"k1","n":"{{jwk.N}}","e":"{{jwk.E}}"}]}""")));
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes($"logout_token={logoutToken}"));
        var options = Options.Create(new AuthagonalBffOptions { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret" });

        await BffEndpoints.BackChannelLogoutAsync(context, options, oidc, new Resolver(Tenant), store, new Records(), default);
    }

    [Fact]
    public async Task AStoreErrorAtLogin_LeavesWithTheReferenceInPlaceOfTheNewSessionId()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "k1" };
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "k1" });
        var idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://idp.example",
            Audience = "bff",
            Claims = new Dictionary<string, object> { ["sub"] = "user-1", ["nonce"] = "nonce-1" },
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        });
        var oidc = new BffOidcConfig(null, new HttpClient(new Discovery(
            $$"""{"keys":[{"kty":"RSA","use":"sig","kid":"k1","n":"{{jwk.N}}","e":"{{jwk.E}}"}]}""")));
        var options = Options.Create(new AuthagonalBffOptions { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret" });
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("app.example");
        context.Request.Headers.Cookie = $"{options.Value.CorrelationCookieName}=c";
        var store = new Store { FailWrites = true };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => BffEndpoints.CallbackAsync(
            context, "code-1", "state-1", null, options, oidc, new Tokens { Code = () => new("access-1", "refresh-1", idToken, 3600) },
            new Resolver(Tenant), store, new Correlation(), new Records(), default));

        var id = store.Refused!;
        var reference = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..12].ToLowerInvariant();
        Assert.DoesNotContain(id, error.ToString(), StringComparison.Ordinal);
        Assert.Contains($"agbff:sess:{reference}", error.ToString(), StringComparison.Ordinal);
    }

    private static void AssertNamedByReference(Exception error)
    {
        Assert.DoesNotContain(Id, error.ToString(), StringComparison.Ordinal);
        Assert.Contains($"agbff:sess:{Ref}", error.ToString(), StringComparison.Ordinal);
    }

    private static async Task RequestAsync(Records log, Store store, string endpoint)
    {
        var options = Options.Create(new AuthagonalBffOptions
        {
            Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", TokenEndpointResources = ["r"],
        });
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Headers.Cookie = $"{options.Value.CookieName}={Id}";
        context.Request.Headers[options.Value.AntiForgeryHeader] = "1";
        context.Request.QueryString = new QueryString("?resource=r");
        store.Seed(Session());
        var refresher = Coordinator(log, store, new Tokens());
        await (endpoint switch
        {
            "user" => BffEndpoints.UserAsync(context, options, store, refresher, default),
            "proxy" => BffProxy.ProxyAsync(context, options, store, refresher, null!, null!, log, default),
            "token" => BffEndpoints.TokenAsync(context, options, store, refresher, null!, default),
            _ => BffEndpoints.WsTicketAsync(context, options, store, refresher, null!, null!, default),
        });
    }

    private static async Task LogoutAsync(Records log, Store store)
    {
        var options = Options.Create(new AuthagonalBffOptions { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret" });
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Headers.Cookie = $"{options.Value.CookieName}={Id}";
        store.Seed(Session());
        await BffEndpoints.LogoutAsync(
            context, null, options, store, Coordinator(log, store, new Tokens()), new Resolver(Tenant), null!, log, default);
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

    private sealed class Records : ILoggerFactory
    {
        private readonly ConcurrentQueue<Record> _all = new();
        public IReadOnlyCollection<Record> All => _all;
        public ILogger<T> For<T>() => new Logger<T>(this);
        public ILogger CreateLogger(string categoryName) => For<Records>();
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }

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
        public bool FailReads { get; init; }
        public bool FailRemovals { get; init; }
        public Exception? ReadError { get; init; }
        public Exception? RemovalByClaimError { get; init; }
        /// <summary>The id of the last session the store would not take.</summary>
        public string? Refused { get; private set; }
        public TimeSpan Delay { get; init; }
        public void Seed(BffSession session) => _session = session;

        public async Task<BffSession?> GetAsync(string id, CancellationToken ct = default)
        {
            await Task.Delay(Delay, ct);
            if (ReadError is not null)
                throw ReadError;
            return FailReads ? throw new InvalidOperationException($"GET agbff:sess:{id} timed out") : _session;
        }

        public Task SetAsync(BffSession session, CancellationToken ct = default)
        {
            if (FailWrites)
            {
                Refused = session.SessionId;
                throw new InvalidOperationException($"SET agbff:sess:{session.SessionId} timed out");
            }
            _session = session;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string id, CancellationToken ct = default)
        {
            if (FailRemovals) throw new InvalidOperationException($"DEL agbff:sess:{id} timed out");
            _session = null;
            return Task.CompletedTask;
        }
        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => ByClaim();
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => ByClaim();

        private Task<int> ByClaim() =>
            RemovalByClaimError is null ? Task.FromResult(0) : Task.FromException<int>(RemovalByClaimError);
    }

    private sealed class LockingStore : Store, IBffRefreshLockStore
    {
        public bool FailAcquire { get; init; }
        public bool FailRelease { get; init; }
        /// <summary>Another instance holds the lock.</summary>
        public bool Held { get; init; }

        public async Task<bool> TryAcquireRefreshLockAsync(string sessionId, TimeSpan ttl, CancellationToken ct = default)
        {
            await Task.Delay(Delay, ct);
            return FailAcquire ? throw new InvalidOperationException($"SET agbff:lock:{sessionId} failed") : !Held;
        }

        public Task ReleaseRefreshLockAsync(string sessionId, CancellationToken ct = default) =>
            FailRelease ? throw new InvalidOperationException($"DEL agbff:lock:{sessionId} failed") : Task.CompletedTask;
    }

    private sealed class Leases : ILeaseProvider
    {
        /// <summary>Another instance holds every lease.</summary>
        public bool Held { get; init; }
        public bool FailRelease { get; init; }
        public bool FailAcquire { get; init; }

        public Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default) =>
            FailAcquire ? throw new InvalidOperationException($"lease {resource} could not be taken") : Task.FromResult(!Held);

        public Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default) =>
            FailRelease ? throw new InvalidOperationException($"lease {resource} could not be released") : Task.CompletedTask;
    }

    private sealed class Tokens : ITokenClient
    {
        public Func<TokenResult> Refresh { get; init; } = () => new("access-2", "refresh-2", "id-2", 3600);
        public Func<TokenResult> Exchange { get; init; } = () => new("exchanged", null, null, 3600);
        public Action Revoke { get; init; } = () => { };
        public Func<TokenResult> Code { get; init; } = () => throw new NotSupportedException();

        public Task<TokenResult> RefreshAsync(BffTenantConfig t, string refreshToken, CancellationToken ct = default) =>
            Task.FromResult(Refresh());
        public Task<TokenResult> ExchangeTokenAsync(BffTenantConfig t, string s, IReadOnlyDictionary<string, string>? e = null, string? scope = null, CancellationToken ct = default) =>
            Task.FromResult(Exchange());
        public Task RevokeAsync(BffTenantConfig t, string refreshToken, CancellationToken ct = default)
        {
            Revoke();
            return Task.CompletedTask;
        }
        public Task<TokenResult> ExchangeCodeAsync(BffTenantConfig t, string c, string r, string v, CancellationToken ct = default) =>
            Task.FromResult(Code());
    }

    /// <summary>The correlation cookie of one login, unprotected.</summary>
    private sealed class Correlation : ICookieProtector
    {
        public string Protect(string plaintext, string purpose) => plaintext;

        public bool TryUnprotect(string protectedText, string purpose, out string plaintext)
        {
            plaintext = """{"state":"state-1","codeVerifier":"v","nonce":"nonce-1","returnUrl":"/","tenantKey":null}""";
            return true;
        }
    }

    private sealed class Discovery(string keys) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("openid-configuration", StringComparison.Ordinal)
                ? """
                  {"issuer":"https://idp.example","authorization_endpoint":"https://idp.example/a",
                   "token_endpoint":"https://idp.example/token","jwks_uri":"https://idp.example/jwks"}
                  """
                : keys;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class QuietException(Exception inner) : Exception("store down", inner)
    {
        public override string ToString() => Message;
    }

    private sealed class FailingCache : IDistributedCache
    {
        public bool ReadFails { get; init; }
        public Func<string, Exception> WriteError { get; init; } = key => new IOException($"SET {key} timed out");

        public byte[]? Get(string key) => ReadFails ? throw new IOException($"GET {key} timed out") : null;
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw WriteError(key);
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => throw WriteError(key);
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
