using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Authagonal.Bff;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>Logout revokes the refresh token at the endpoint the discovery document advertises.</summary>
public sealed class BffLogoutRevocationTests
{
    [Fact]
    public async Task RevokeAsync_PostsTheRefreshTokenToTheAdvertisedEndpoint()
    {
        await using var idp = Idp.Start();
        var tenant = new BffTenantConfig { Authority = idp.Authority, ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };
        var tokens = new AuthagonalTokenClient(new PlainFactory(), new BffOidcConfig());

        await tokens.RevokeAsync(tenant, "refresh-1");

        Assert.Contains("token=refresh-1", Assert.Single(idp.Revocations));
    }

    [Fact]
    public async Task APlaintextRevocationEndpoint_IsDroppedAndTheRestOfTheDocumentIsUsed()
    {
        var log = new Lines();
        var oidc = new BffOidcConfig(log, new HttpClient(new Https()));

        var config = await oidc.GetAsync("https://idp.example");
        await oidc.GetAsync("https://idp.example");

        Assert.Equal("https://idp.example/token", config.TokenEndpoint);
        Assert.Null(config.RevocationEndpoint);
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("revocation_endpoint", warning);
        Assert.Contains("http://idp.example/revoke", warning);
    }

    [Fact]
    public async Task NoTokenIsSentToAPlaintextRevocationEndpoint_AndRefreshStillWorks()
    {
        var sent = new Https();
        var tenant = new BffTenantConfig { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };
        var tokens = new AuthagonalTokenClient(new HandlerFactory(sent), new BffOidcConfig(null, new HttpClient(new Https())));

        var result = await tokens.RefreshAsync(tenant, "refresh-1");
        await tokens.RevokeAsync(tenant, "refresh-2");

        Assert.Equal("access-2", result.AccessToken);
        Assert.Equal("https://idp.example/token", Assert.Single(sent.Posts));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    public async Task ARefusedRevocation_IsLoggedOnceWithItsStatus_AndNotSentAgain(int status)
    {
        var (posts, warnings) = await SignOutAsync(null, (status, null), (200, null));

        Assert.Equal(1, posts);
        var warning = Assert.Single(warnings);
        Assert.Contains(status.ToString(), warning);
        Assert.DoesNotContain("refresh-token-7Hq2", warning);
        Assert.DoesNotContain("client-secret-9Xv4", warning);
        Assert.DoesNotContain("error_description", warning);
    }

    [Fact]
    public async Task ARateLimitedRevocation_IsSentAgain()
    {
        var (posts, warnings) = await SignOutAsync(TimeSpan.FromMilliseconds(500), (429, null), (200, null));

        Assert.Equal(2, posts);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task TheSecondAttempt_WaitsAsLongAsRetryAfterAsks()
    {
        var (posts, warnings) = await SignOutAsync(TimeSpan.FromSeconds(1), (429, "1"), (200, null));

        Assert.Equal(2, posts);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetryAfterBeyondTheSignOutsWait_IsNotWaitedFor(bool asADate)
    {
        var after = asADate ? DateTimeOffset.UtcNow.AddHours(1).ToString("R") : "3600";

        // The clock is never moved, so a sign-out that waited for anything would not return.
        var (posts, warnings) = await SignOutAsync(null, (429, after), (200, null));

        Assert.Equal(1, posts);
        Assert.Contains("429", Assert.Single(warnings));
    }

    /// <summary>Signs a session out against a revocation endpoint that gives <paramref name="answers"/> in turn.
    /// <paramref name="pause"/> is how long the second attempt should wait, or null if there should be none.</summary>
    private static async Task<(int Posts, string[] Warnings)> SignOutAsync(
        TimeSpan? pause, params (int Status, string? RetryAfter)[] answers)
    {
        var clock = new RevocationClock();
        await using var idp = Idp.Start(answers);
        var tenant = new BffTenantConfig { Authority = idp.Authority, ClientId = "bff", ClientSecret = "client-secret-9Xv4", Scope = ["openid"] };
        var warnings = new ConcurrentQueue<string>();
        var services = new ServiceCollection()
            .AddSingleton<IHttpClientFactory>(new PlainFactory())
            .AddSingleton(new BffOidcConfig())
            .AddSingleton<ILogger<AuthagonalTokenClient>>(new Lines<AuthagonalTokenClient>(warnings))
            .BuildServiceProvider();
        var options = Options.Create(new AuthagonalBffOptions { Authority = idp.Authority, ClientId = "bff", ClientSecret = "client-secret-9Xv4" });
        var store = new DistributedCacheBffSessionStore(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var coordinator = new BffRefreshCoordinator(
            ActivatorUtilities.CreateInstance<AuthagonalTokenClient>(services), store, new StaticBffTenantResolver(options),
            options, new Lines<BffRefreshCoordinator>(warnings), time: clock);
        var session = new BffSession
        {
            SessionId = "session-1", Subject = "user-1", IdToken = "id-1", AccessToken = "access-1",
            RefreshToken = "refresh-token-7Hq2", AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(8), CreatedAt = DateTimeOffset.UtcNow,
        };
        await store.SetAsync(session);

        var signOut = coordinator.EndSessionAsync(session, tenant);
        if (pause is { } wait)
        {
            await clock.StartedAsync(wait);
            clock.Advance(wait - TimeSpan.FromMilliseconds(1));
            Assert.Single(idp.Revocations);
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        await signOut.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await store.GetAsync(session.SessionId));
        return (idp.Revocations.Count, warnings.ToArray());
    }

    /// <summary>An https identity provider whose document names one plaintext endpoint.</summary>
    private sealed class Https : HttpMessageHandler
    {
        public ConcurrentQueue<string> Posts { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Post)
                Posts.Enqueue(url);
            var body = url.EndsWith("/.well-known/openid-configuration")
                ? """{"issuer":"https://idp.example","token_endpoint":"https://idp.example/token","revocation_endpoint":"http://idp.example/revoke"}"""
                : """{"access_token":"access-2","refresh_token":"refresh-2","expires_in":3600}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Lines : Lines<BffOidcConfig>;

    private class Lines<T>(ConcurrentQueue<string>? into = null) : ILogger<T>
    {
        public ConcurrentQueue<string> Warnings { get; } = into ?? new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Enqueue($"{formatter(state, exception)} {exception}");
        }
    }

    private sealed class PlainFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class Idp : IAsyncDisposable
    {
        private readonly HttpListener _l = new();
        private readonly Task _loop;
        public string Authority { get; }
        public ConcurrentQueue<string> Revocations { get; } = new();

        private Idp((int Status, string? RetryAfter)[] answers)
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
                    var body = "{}";
                    if (c.Request.Url!.AbsolutePath.EndsWith("/.well-known/openid-configuration"))
                        body = $"{{\"issuer\":\"{Authority}\",\"revocation_endpoint\":\"{Authority}/revoke\"}}";
                    else if (c.Request.Url.AbsolutePath == "/revoke")
                    {
                        var form = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
                        Revocations.Enqueue(form);
                        if (Revocations.Count <= answers.Length)
                        {
                            var (status, retryAfter) = answers[Revocations.Count - 1];
                            c.Response.StatusCode = status;
                            if (retryAfter is not null)
                                c.Response.AddHeader("Retry-After", retryAfter);
                            // An error body that repeats the request, so that a logged body would show the token.
                            if (status != 200)
                                body = $"{{\"error\":\"invalid_client\",\"error_description\":\"{form}\"}}";
                        }
                    }
                    var bytes = Encoding.UTF8.GetBytes(body);
                    c.Response.ContentType = "application/json";
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
            });
        }

        public static Idp Start(params (int Status, string? RetryAfter)[] answers) => new(answers);

        public async ValueTask DisposeAsync()
        {
            _l.Stop(); _l.Close();
            await _loop;
        }
    }
}
