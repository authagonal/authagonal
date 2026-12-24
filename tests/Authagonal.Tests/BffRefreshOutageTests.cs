using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Authagonal.Bff;
using Authagonal.Core.Clustering;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>What each BFF route answers while the identity provider cannot be reached, and what stays cached.</summary>
public sealed class BffRefreshOutageTests
{
    private static BffTokenException Unavailable() => new("Token endpoint returned 503", 503, null);

    [Fact]
    public async Task User_AnswersAsForALiveSession_AndLeavesTheCookie()
    {
        await using var host = await Host.StartAsync(Unavailable());
        var session = await host.SignInAsync(accessTokenExpiresIn: TimeSpan.FromSeconds(-1));

        var response = await host.GetAsync("/bff/user");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("isAuthenticated").GetBoolean());
        Assert.Equal("Pat", body.RootElement.GetProperty("claims").GetProperty("name").GetString());
        // The field is the session's own cap, not the dead access token's expiry.
        Assert.Equal(session.ExpiresAt, body.RootElement.GetProperty("sessionExpiresAt").GetDateTimeOffset());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.DoesNotContain("access-1", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/bff/api/orders", false)]
    [InlineData("/bff/api/orders", true)]   // a signed-in caller is never forwarded as an anonymous one
    [InlineData("/bff/ws-ticket", false)]
    [InlineData("/bff/token?resource=https://api.example", false)]
    public async Task PathsThatNeedALiveToken_Answer503WithRetryAfter(string path, bool allowAnonymous)
    {
        await using var host = await Host.StartAsync(Unavailable(), allowAnonymous);
        await host.SignInAsync(accessTokenExpiresIn: TimeSpan.FromSeconds(-1));

        var response = await host.GetAsync(path);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 5);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.NotNull(await host.Store.GetAsync("s1"));
    }

    [Theory]
    [InlineData("/bff/user", HttpStatusCode.OK)]
    [InlineData("/bff/api/orders", HttpStatusCode.Unauthorized)]
    public async Task TheSessionCap_StillAppliesDuringAnOutage(string path, HttpStatusCode expected)
    {
        await using var host = await Host.StartAsync(Unavailable());
        await host.SignInAsync(accessTokenExpiresIn: TimeSpan.FromSeconds(-1), sessionExpiresIn: TimeSpan.FromSeconds(1));
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        var response = await host.GetAsync(path);

        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain("\"isAuthenticated\":true", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectedGrant_StillSignsOut()
    {
        await using var host = await Host.StartAsync(new BffTokenException("rejected", 400, "invalid_grant"));
        await host.SignInAsync(accessTokenExpiresIn: TimeSpan.FromSeconds(30));

        var response = await host.GetAsync("/bff/user");

        Assert.Equal("{\"isAuthenticated\":false}", await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.Contains("Set-Cookie"));
        Assert.Null(await host.Store.GetAsync("s1"));
    }

    [Fact]
    public void AMessageOnlyException_KeepsItsMeaning()
    {
        Assert.True(new BffTokenException("rejected").RejectsGrant);
        Assert.False(new BffTokenException("bad gateway", 502, null).RejectsGrant);
    }

    [Fact]
    public async Task AStuckLockHolderWithAnExpiredToken_IsRetryableRatherThanSignedOut()
    {
        var store = new LockedElsewhereStore();
        var session = new BffSession
        {
            SessionId = "s1", Subject = "u", IdToken = "i", AccessToken = "a", RefreshToken = "r",
            AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };
        await store.SetAsync(session);
        var coordinator = new BffRefreshCoordinator(
            new FailingTokens(Unavailable()), store, new Resolver(),
            Options.Create(new AuthagonalBffOptions { RefreshThresholdSeconds = 60 }),
            NullLogger<BffRefreshCoordinator>.Instance);

        await Assert.ThrowsAsync<BffRefreshUnavailableException>(() => coordinator.EnsureFreshAsync(session));
        Assert.NotNull(await store.GetAsync("s1"));
    }

    [Theory]
    [InlineData("503")]
    [InlineData("refused")]   // a 200 that does not pass the trust checks
    public async Task AFailedRefetch_LeavesTheCachedDiscoveryDocumentInUse(string failure)
    {
        using var idp = new Discovery();
        var config = new BffOidcConfig();
        var first = await config.GetAsync(idp.Authority);

        idp.Mode = failure;
        config.RequestRefresh(idp.Authority);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(first.TokenEndpoint, (await config.GetAsync(idp.Authority)).TokenEndpoint);
            await Task.Delay(25);
        }

        // One attempt, not one per call. (HttpDocumentRetriever itself retries a 503 once.)
        Assert.InRange(idp.Hits, 2, 3);
    }

    [Fact]
    public async Task ARefusedFirstDocument_IsNotHeldOnTo()
    {
        using var idp = new Discovery { Mode = "refused" };
        var config = new BffOidcConfig();
        await Assert.ThrowsAsync<InvalidOperationException>(() => config.GetAsync(idp.Authority));
        idp.Mode = "ok";
        Assert.Equal(idp.Authority, (await config.GetAsync(idp.Authority)).Issuer);
    }

    private sealed class Discovery : IDisposable
    {
        private readonly HttpListener _listener = new();
        private int _hits;
        public volatile string Mode = "ok";
        public string Authority { get; }
        public int Hits => Volatile.Read(ref _hits);

        public Discovery()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Authority = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            probe.Stop();
            _listener.Prefixes.Add(Authority + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); } catch { return; }
                    var metadata = context.Request.Url!.AbsolutePath.EndsWith("openid-configuration", StringComparison.Ordinal);
                    if (metadata) Interlocked.Increment(ref _hits);
                    var mode = Mode;
                    var body = !metadata ? "{\"keys\":[]}"
                        : mode == "refused" ? "{}"
                        : $"{{\"issuer\":\"{Authority}\",\"token_endpoint\":\"{Authority}/token\",\"jwks_uri\":\"{Authority}/jwks\"}}";
                    context.Response.StatusCode = mode == "503" ? 503 : 200;
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                    context.Response.Close();
                }
            });
        }

        public void Dispose() => _listener.Close();
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private Host(WebApplication app)
        {
            _app = app;
            _client = app.GetTestClient();
        }

        public IBffSessionStore Store => _app.Services.GetRequiredService<IBffSessionStore>();

        public static async Task<Host> StartAsync(Exception refreshFailure, bool allowAnonymous = false)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<ITokenClient>(new FailingTokens(refreshFailure));
            builder.Services.AddAuthagonalBff(o =>
            {
                o.Authority = "https://auth.test";
                o.ClientId = "bff";
                o.ClientSecret = "secret";
                o.WsTicketsEnabled = true;
                o.TokenEndpointEnabled = true;
                o.TokenEndpointResources.Add("https://api.example");
                o.AllowAnonymousProxyRequests = allowAnonymous;
                o.Upstreams.Add(new BffUpstream { Prefix = "/orders", TargetBaseUrl = "http://127.0.0.1:1" });
            });
            var app = builder.Build();
            app.MapAuthagonalBff();
            await app.StartAsync();
            return new Host(app);
        }

        public async Task<BffSession> SignInAsync(TimeSpan accessTokenExpiresIn, TimeSpan? sessionExpiresIn = null)
        {
            var session = new BffSession
            {
                SessionId = "s1", Subject = "u", IdToken = "i", AccessToken = "access-1", RefreshToken = "refresh-1",
                AccessTokenExpiresAt = DateTimeOffset.UtcNow + accessTokenExpiresIn,
                ExpiresAt = DateTimeOffset.UtcNow + (sessionExpiresIn ?? TimeSpan.FromHours(1)),
                Claims = new Dictionary<string, string> { ["name"] = "Pat" },
            };
            await Store.SetAsync(session);
            return session;
        }

        public Task<HttpResponseMessage> GetAsync(string path)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Authagonal-Bff", "1");
            request.Headers.Add("Cookie", "__Host-agbff=s1");
            return _client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class FailingTokens(Exception failure) : ITokenClient
    {
        public Task<TokenResult> ExchangeCodeAsync(BffTenantConfig tenant, string code, string redirectUri, string codeVerifier, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TokenResult> RefreshAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default) => Task.FromException<TokenResult>(failure);
        public Task RevokeAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default) => Task.CompletedTask;
        public Task<TokenResult> ExchangeTokenAsync(BffTenantConfig tenant, string subjectToken, IReadOnlyDictionary<string, string>? extraParameters = null, string? scope = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Resolver : IBffTenantResolver
    {
        private static readonly BffTenantConfig Tenant = new() { Authority = "https://auth.test", ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };
        public Task<BffTenantConfig?> ResolveAsync(string? tenantKey, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(Tenant);
        public Task<BffTenantConfig?> ResolveByIssuerAsync(string issuer, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(Tenant);
    }

    private sealed class LockedElsewhereStore : IBffSessionStore, IBffRefreshLockStore
    {
        private readonly ConcurrentDictionary<string, BffSession> _sessions = new();
        public Task<BffSession?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult(_sessions.GetValueOrDefault(id));
        public Task SetAsync(BffSession s, CancellationToken ct = default) { _sessions[s.SessionId] = s; return Task.CompletedTask; }
        public Task RemoveAsync(string id, CancellationToken ct = default) { _sessions.TryRemove(id, out _); return Task.CompletedTask; }
        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<bool> TryAcquireRefreshLockAsync(string sessionId, TimeSpan ttl, CancellationToken ct = default) => Task.FromResult(false);
        public Task ReleaseRefreshLockAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;
    }
}
