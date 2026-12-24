using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Authagonal.Bff;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A transient IdP failure (5xx / 429) on the token endpoint during refresh must not end the
/// session; only a rejected grant (a 4xx invalid_grant) should. Drives the REAL
/// AuthagonalTokenClient + BffOidcConfig + BffRefreshCoordinator against a loopback fake IdP.
/// </summary>
public sealed class BffRefreshTransientFailureTests
{
    [Theory]
    [InlineData(503)]
    [InlineData(500)]
    [InlineData(429)]
    public async Task TransientTokenEndpointFailure_KeepsTheSession(int status)
    {
        await using var idp = FakeIdp.Start(status, "{\"error\":\"temporarily_unavailable\"}");
        var (coordinator, store, session) = await ArrangeAsync(idp);

        var result = await coordinator.EnsureFreshAsync(session);

        Assert.Equal(1, idp.TokenCalls); // the refresh really reached the token endpoint
        // Safe behaviour: the refresh token was never rejected, so the session must survive.
        Assert.NotNull(await store.GetAsync(session.SessionId));
        _ = result;
    }

    [Fact]
    public async Task Control_InvalidGrant400_RemovesTheSession()
    {
        await using var idp = FakeIdp.Start(400, "{\"error\":\"invalid_grant\"}");
        var (coordinator, store, session) = await ArrangeAsync(idp);

        var result = await coordinator.EnsureFreshAsync(session);

        Assert.Equal(1, idp.TokenCalls);
        Assert.Null(result);
        Assert.Null(await store.GetAsync(session.SessionId));
    }

    [Theory]
    [InlineData(408, "{\"error\":\"temporarily_unavailable\"}")]
    [InlineData(500, "{\"error\":\"invalid_grant\"}")]   // not a 4xx, so not the endpoint's verdict on the grant
    [InlineData(400, "{\"error\":\"invalid_request\"}")]
    [InlineData(401, "{\"error\":\"unauthorized_client\"}")]
    [InlineData(401, "{\"error\":\"invalid_client\"}")]
    [InlineData(400, "{\"error\":\"invalid_client\"}")]
    [InlineData(403, "<html>blocked</html>")]
    [InlineData(400, "[]")]
    [InlineData(302, "")]
    [InlineData(200, "<html>captive portal</html>")]
    [InlineData(200, "{}")]
    public async Task AnythingButARejectedGrant_KeepsTheSession_AndCarriesOnWithTheLiveToken(int status, string body)
    {
        await using var idp = FakeIdp.Start(status, body);
        var (coordinator, store, session) = await ArrangeAsync(idp);

        var result = await coordinator.EnsureFreshAsync(session);

        Assert.Equal("access-1", result?.AccessToken);
        Assert.NotNull(await store.GetAsync(session.SessionId));
    }

    /// <summary>What the token endpoint answers while a grant row is too busy to write.</summary>
    [Fact]
    public async Task ABusyGrant503_KeepsTheSessionAndItsRefreshToken()
    {
        await using var idp = FakeIdp.Start(503, "{\"error\":\"temporarily_unavailable\"}", "2");
        var (coordinator, store, session) = await ArrangeAsync(idp);
        var presented = session.RefreshToken;
        Assert.NotNull(presented);

        var result = await coordinator.EnsureFreshAsync(session);

        Assert.Equal(1, idp.TokenCalls);
        Assert.Equal("access-1", result?.AccessToken);
        Assert.Equal(presented, (await store.GetAsync(session.SessionId))?.RefreshToken);
    }

    [Fact]
    public async Task TheLogOfARefusedRefresh_IsAWarningNamingTheOAuthErrorCode()
    {
        await using var idp = FakeIdp.Start(401, "{\"error\":\"invalid_client\"}");
        var log = new Recorder();
        var (coordinator, _, session) = await ArrangeAsync(idp.Authority, log);

        await coordinator.EnsureFreshAsync(session);

        var (level, message) = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("401 invalid_client", message);
    }

    [Theory]
    [InlineData(429, "30", 30)]
    [InlineData(503, "date", 40)]
    [InlineData(429, "3600", 60)]
    [InlineData(503, "2", 2)] // what the token endpoint names on a busy grant: not raised to the 5 s
    [InlineData(503, "1", 1)]
    [InlineData(503, "0", 1)]
    [InlineData(429, "2", 5)]
    [InlineData(503, "soon", 5)]
    [InlineData(500, "30", 5)]
    public async Task RetryAfterOnA429Or503_PutsOffTheNextAttempt_ByAtMostAMinute(int status, string retryAfter, int seconds)
    {
        if (retryAfter == "date")
            retryAfter = DateTimeOffset.UtcNow.AddSeconds(seconds).ToString("r");
        await using var idp = FakeIdp.Start(status, "{}", retryAfter);
        var (coordinator, _, session) = await ArrangeAsync(idp);
        session.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);

        var refused = await Assert.ThrowsAsync<BffRefreshUnavailableException>(() => coordinator.EnsureFreshAsync(session));

        // A date has whole seconds, so it can name up to one less than was meant.
        Assert.InRange(refused.RetryAfterSeconds, seconds - 1, seconds);
    }

    [Fact]
    public async Task TheNextAttemptIsNotMadeBeforeRetryAfter()
    {
        await using var idp = FakeIdp.Start(429, "{}", "8");
        var (coordinator, _, session) = await ArrangeAsync(idp);

        await coordinator.EnsureFreshAsync(session);
        await Task.Delay(TimeSpan.FromSeconds(5.5));
        await coordinator.EnsureFreshAsync(session);
        Assert.Equal(1, idp.TokenCalls);

        await Task.Delay(TimeSpan.FromSeconds(3));
        await coordinator.EnsureFreshAsync(session);
        Assert.Equal(2, idp.TokenCalls);
    }

    /// <summary>A grace-window retry at the identity provider has to come back while the window is open.</summary>
    [Fact]
    public async Task AShortRetryAfterOnA503_IsTakenAtItsWord()
    {
        await using var idp = FakeIdp.Start(503, "{}", "2");
        var (coordinator, _, session) = await ArrangeAsync(idp);

        await coordinator.EnsureFreshAsync(session);
        await coordinator.EnsureFreshAsync(session);
        Assert.Equal(1, idp.TokenCalls);

        await Task.Delay(TimeSpan.FromSeconds(2.5));
        await coordinator.EnsureFreshAsync(session);
        Assert.Equal(2, idp.TokenCalls);
    }

    [Fact]
    public async Task ExpiredAccessToken_IsReportedAsRetryable_AndTheIdpIsNotAskedAgainAtOnce()
    {
        await using var idp = FakeIdp.Start(503, "{}");
        var (coordinator, store, session) = await ArrangeAsync(idp);
        session.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);

        var first = await Assert.ThrowsAsync<BffRefreshUnavailableException>(() => coordinator.EnsureFreshAsync(session));
        var second = await Assert.ThrowsAsync<BffRefreshUnavailableException>(() => coordinator.EnsureFreshAsync(session));

        Assert.Equal(5, first.RetryAfterSeconds);
        Assert.InRange(second.RetryAfterSeconds, 1, 5);
        Assert.Equal(1, idp.TokenCalls);
        Assert.NotNull(await store.GetAsync(session.SessionId));

        await Task.Delay(TimeSpan.FromSeconds(5.2));
        await Assert.ThrowsAsync<BffRefreshUnavailableException>(() => coordinator.EnsureFreshAsync(session));
        Assert.Equal(2, idp.TokenCalls);
    }

    [Fact]
    public async Task TheExceptionCarriesTheStatusAndTheOAuthErrorCode()
    {
        await using var idp = FakeIdp.Start(429, "{\"error\":\"slow_down\"}");
        var tokens = new AuthagonalTokenClient(new PlainFactory(), new BffOidcConfig());
        var tenant = new BffTenantConfig { Authority = idp.Authority, ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };

        var ex = await Assert.ThrowsAsync<BffTokenException>(() => tokens.RefreshAsync(tenant, "refresh-1"));

        Assert.Equal(429, ex.StatusCode);
        Assert.Equal("slow_down", ex.Error);
    }

    [Fact]
    public async Task NoAnswerAtAll_KeepsTheSession()
    {
        // Nothing listens at the authority: discovery itself fails with a connection error.
        var (coordinator, store, session) = await ArrangeAsync("http://127.0.0.1:1");

        var result = await coordinator.EnsureFreshAsync(session);

        Assert.Equal("access-1", result?.AccessToken);
        Assert.NotNull(await store.GetAsync(session.SessionId));
    }

    private static Task<(BffRefreshCoordinator, Store, BffSession)> ArrangeAsync(FakeIdp idp) => ArrangeAsync(idp.Authority);

    private static async Task<(BffRefreshCoordinator, Store, BffSession)> ArrangeAsync(
        string authority, ILogger<BffRefreshCoordinator>? logger = null)
    {
        var store = new Store();
        var tenant = new BffTenantConfig
        {
            Authority = authority, ClientId = "bff", ClientSecret = "secret",
            Scope = ["openid", "offline_access"],
        };
        var tokens = new AuthagonalTokenClient(new PlainFactory(), new BffOidcConfig());
        var options = Options.Create(new AuthagonalBffOptions
        {
            Authority = authority, ClientId = "bff", ClientSecret = "secret", RefreshThresholdSeconds = 60,
        });
        var coordinator = new BffRefreshCoordinator(
            tokens, store, new Resolver(tenant), options, logger ?? NullLogger<BffRefreshCoordinator>.Instance);

        var session = new BffSession
        {
            SessionId = "session-1", Subject = "user-1", IdToken = "id-1", AccessToken = "access-1",
            RefreshToken = "refresh-1",
            AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30), // inside the 60s threshold
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(8), CreatedAt = DateTimeOffset.UtcNow,
        };
        await store.SetAsync(session);
        return (coordinator, store, session);
    }

    private sealed class Recorder : ILogger<BffRefreshCoordinator>
    {
        public ConcurrentQueue<(LogLevel, string)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((level, formatter(state, ex)));
    }

    private sealed class PlainFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class Resolver(BffTenantConfig tenant) : IBffTenantResolver
    {
        public Task<BffTenantConfig?> ResolveAsync(string? tenantKey, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(tenant);
        public Task<BffTenantConfig?> ResolveByIssuerAsync(string issuer, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(tenant);
    }

    private sealed class Store : IBffSessionStore
    {
        private readonly ConcurrentDictionary<string, BffSession> _s = new();
        public Task<BffSession?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult(_s.TryGetValue(id, out var s) ? s : null);
        public Task SetAsync(BffSession s, CancellationToken ct = default) { _s[s.SessionId] = s; return Task.CompletedTask; }
        public Task RemoveAsync(string id, CancellationToken ct = default) { _s.TryRemove(id, out _); return Task.CompletedTask; }
        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
    }

    /// <summary>Loopback IdP: serves discovery OK, and answers every token POST with the given status/body.</summary>
    private sealed class FakeIdp : IAsyncDisposable
    {
        private readonly HttpListener _l = new();
        private readonly Task _loop;
        private int _tokenCalls;
        public string Authority { get; }
        public int TokenCalls => Volatile.Read(ref _tokenCalls);

        private FakeIdp(int tokenStatus, string tokenBody, string? retryAfter)
        {
            var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            port.Start();
            var p = ((IPEndPoint)port.LocalEndpoint).Port;
            port.Stop();
            Authority = $"http://127.0.0.1:{p}";
            _l.Prefixes.Add(Authority + "/");
            _l.Start();
            _loop = Task.Run(async () =>
            {
                while (_l.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _l.GetContextAsync(); } catch { return; }
                    string body; int status;
                    if (c.Request.Url!.AbsolutePath.EndsWith("/.well-known/openid-configuration"))
                    {
                        status = 200;
                        body = $"{{\"issuer\":\"{Authority}\",\"token_endpoint\":\"{Authority}/connect/token\",\"jwks_uri\":\"{Authority}/jwks\",\"authorization_endpoint\":\"{Authority}/authorize\"}}";
                    }
                    else if (c.Request.Url.AbsolutePath == "/connect/token")
                    {
                        Interlocked.Increment(ref _tokenCalls);
                        status = tokenStatus; body = tokenBody;
                    }
                    else if (c.Request.Url.AbsolutePath == "/jwks") { status = 200; body = "{\"keys\":[]}"; }
                    else { status = 404; body = "{}"; }
                    var bytes = Encoding.UTF8.GetBytes(body);
                    c.Response.StatusCode = status;
                    c.Response.ContentType = "application/json";
                    if (retryAfter is not null && c.Request.Url.AbsolutePath == "/connect/token")
                        c.Response.Headers["Retry-After"] = retryAfter;
                    c.Response.ContentLength64 = bytes.Length;
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
            });
        }

        public static FakeIdp Start(int status, string body, string? retryAfter = null) => new(status, body, retryAfter);

        public async ValueTask DisposeAsync()
        {
            _l.Stop(); _l.Close();
            await _loop;
        }
    }
}
